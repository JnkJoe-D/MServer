using Dapper;
using Game.Online.Protocol;
using MySqlConnector;

namespace MServer.Online;

/// <summary>同一玩家次元内的养成写入按 player_realm 行串行化。</summary>
internal sealed class PlayerStore(string connectionString)
{
    private const string InitialRealm = "first-realm";
    private const int StarterDefinition = 1;
    private const int SchemaVersion = 2;

    internal sealed record Account(long Id, byte[] Salt, byte[] PasswordHash);
    private sealed record RealmState(long? ActiveCharacterId, int TrainingCredits);
    private sealed record CharacterRow(long CharacterId, int DefinitionId, int Experience, int Level);
    private sealed record OperationRow(long CharacterId, int DefinitionId, int Experience, int Level, int TrainingCredits);

    public async Task CheckSchemaAsync()
    {
        await using var db = new MySqlConnection(connectionString);
        var version = await db.QuerySingleAsync<int?>("SELECT MAX(version) FROM online_schema_version");
        if (version != SchemaVersion)
            throw new InvalidOperationException($"mserver_online 数据库版本为 {version?.ToString() ?? "未初始化"}，服务要求版本 {SchemaVersion}。请依次执行 Online/sql 中的迁移脚本。");
    }

    public async Task<bool> RegisterAsync(string username, byte[] salt, byte[] passwordHash)
    {
        await using var db = new MySqlConnection(connectionString);
        try
        {
            await db.ExecuteAsync("""
                INSERT INTO online_account (username, salt, password_hash) VALUES (@username, @salt, @passwordHash)
                """, new { username, salt, passwordHash });
            return true;
        }
        catch (MySqlException ex) when (ex.Number == 1062)
        {
            return false;
        }
    }

    public async Task<Account?> FindAccountAsync(string username)
    {
        await using var db = new MySqlConnection(connectionString);
        return await db.QuerySingleOrDefaultAsync<Account>("""
            SELECT account_id AS Id, salt AS Salt, password_hash AS PasswordHash
            FROM online_account WHERE username = @username
            """, new { username });
    }

    public async Task<long> EnsureStarterAsync(long accountId)
    {
        await using var db = new MySqlConnection(connectionString);
        await db.OpenAsync();
        await using var tx = await db.BeginTransactionAsync();
        await db.ExecuteAsync("""
            INSERT INTO online_player (account_id) VALUES (@accountId)
            ON DUPLICATE KEY UPDATE account_id = account_id
            """, new { accountId }, tx);
        var playerId = await db.QuerySingleAsync<long>("""
            SELECT player_id FROM online_player WHERE account_id = @accountId FOR UPDATE
            """, new { accountId }, tx);
        var key = new { playerId, realm = InitialRealm };
        await db.ExecuteAsync("""
            INSERT INTO player_realm (player_id, realm_id) VALUES (@playerId, @realm)
            ON DUPLICATE KEY UPDATE player_id = player_id
            """, key, tx);
        var state = await ReadRealmAsync(db, tx, playerId);
        if (state.ActiveCharacterId == null)
        {
            await db.ExecuteAsync("""
                INSERT INTO owned_character (player_id, realm_id, definition_id)
                VALUES (@playerId, @realm, @definition)
                """, new { playerId, realm = InitialRealm, definition = StarterDefinition }, tx);
            var starterId = await db.QuerySingleAsync<long>("SELECT LAST_INSERT_ID()", transaction: tx);
            await db.ExecuteAsync("""
                UPDATE player_realm SET active_character_id = @starterId
                WHERE player_id = @playerId AND realm_id = @realm
                """, new { playerId, realm = InitialRealm, starterId }, tx);
        }

        await tx.CommitAsync();
        return playerId;
    }

    public async Task<Roster> ReadRosterAsync(long playerId)
    {
        await using var db = new MySqlConnection(connectionString);
        await db.OpenAsync();
        await using var tx = await db.BeginTransactionAsync();
        var state = await ReadRealmAsync(db, tx, playerId);
        var characters = await db.QueryAsync<CharacterRow>("""
            SELECT character_id AS CharacterId, definition_id AS DefinitionId,
                   experience AS Experience, character_level AS `Level`
            FROM owned_character WHERE player_id = @playerId AND realm_id = @realm ORDER BY character_id
            """, new { playerId, realm = InitialRealm }, tx);
        var roster = new Roster
        {
            PlayerId = playerId,
            RealmId = InitialRealm,
            ActiveCharacterId = state.ActiveCharacterId ?? 0,
            TrainingCredits = state.TrainingCredits
        };
        roster.Characters.AddRange(characters.Select(ToOwnedCharacter));
        await tx.CommitAsync();
        return roster;
    }

    public async Task<(OnlineCode Code, TrainingReceipt? Receipt)> TrainAsync(
        long playerId, long characterId, string operationId)
    {
        await using var db = new MySqlConnection(connectionString);
        await db.OpenAsync();
        await using var tx = await db.BeginTransactionAsync();
        var state = await ReadRealmAsync(db, tx, playerId);
        var key = new { playerId, realm = InitialRealm, characterId, operationId };
        var previous = await db.QuerySingleOrDefaultAsync<OperationRow>("""
            SELECT character_id AS CharacterId, definition_id AS DefinitionId,
                   experience AS Experience, character_level AS `Level`, training_credits AS TrainingCredits
            FROM training_operation
            WHERE player_id = @playerId AND realm_id = @realm AND operation_id = @operationId
            """, key, tx);
        if (previous != null)
        {
            if (previous.CharacterId != characterId)
                return (OnlineCode.OperationConflict, null);

            return (OnlineCode.Ok, MakeReceipt(operationId,
                new CharacterRow(previous.CharacterId, previous.DefinitionId, previous.Experience, previous.Level),
                previous.TrainingCredits));
        }

        var character = await db.QuerySingleOrDefaultAsync<CharacterRow>("""
            SELECT character_id AS CharacterId, definition_id AS DefinitionId,
                   experience AS Experience, character_level AS `Level`
            FROM owned_character
            WHERE character_id = @characterId AND player_id = @playerId AND realm_id = @realm
            """, key, tx);
        if (character == null)
            return (OnlineCode.CharacterNotFound, null);
        if (state.TrainingCredits < 1)
            return (OnlineCode.InsufficientTrainingCredit, null);

        var progress = new CharacterProgression(character.Level, character.Experience).Train();
        var upgraded = character with { Experience = progress.Experience, Level = progress.Level };
        var updatedCredits = state.TrainingCredits - 1;

        await db.ExecuteAsync("""
            UPDATE owned_character SET experience = @Experience, character_level = @Level
            WHERE character_id = @CharacterId AND player_id = @playerId AND realm_id = @realm
            """, new { upgraded.Experience, upgraded.Level, upgraded.CharacterId, playerId, realm = InitialRealm }, tx);
        await db.ExecuteAsync("""
            UPDATE player_realm SET training_credits = @updatedCredits
            WHERE player_id = @playerId AND realm_id = @realm
            """, new { playerId, realm = InitialRealm, updatedCredits }, tx);
        await db.ExecuteAsync("""
            INSERT INTO training_operation
                (player_id, realm_id, operation_id, character_id, definition_id, experience, character_level, training_credits)
            VALUES (@playerId, @realm, @operationId, @CharacterId, @DefinitionId, @Experience, @Level, @updatedCredits)
            """, new
            {
                playerId, realm = InitialRealm, operationId,
                upgraded.CharacterId, upgraded.DefinitionId, upgraded.Experience, upgraded.Level, updatedCredits
            }, tx);

        await tx.CommitAsync();
        return (OnlineCode.Ok, MakeReceipt(operationId, upgraded, updatedCredits));
    }

    private static Task<RealmState> ReadRealmAsync(
        MySqlConnection db, MySqlTransaction tx, long playerId) =>
        db.QuerySingleAsync<RealmState>("""
            SELECT active_character_id AS ActiveCharacterId, training_credits AS TrainingCredits
            FROM player_realm WHERE player_id = @playerId AND realm_id = @realm FOR UPDATE
            """, new { playerId, realm = InitialRealm }, tx);

    private static TrainingReceipt MakeReceipt(string operationId, CharacterRow row, int credits) =>
        new() { OperationId = operationId, Character = ToOwnedCharacter(row), TrainingCredits = credits };

    private static OwnedCharacter ToOwnedCharacter(CharacterRow row) => new()
    {
        CharacterId = row.CharacterId,
        DefinitionId = row.DefinitionId,
        Experience = row.Experience,
        Level = row.Level
    };
}
