using Game.Online.Protocol;
using GameServer.Network;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using SuperSocket.Server.Abstractions.Session;

namespace MServer.Online;

internal sealed class ControlGateway(
    ControlSessions sessions, PlayerStore store, WorldSettings world, ILogger<ControlGateway> logger)
{
    private const uint ProtocolVersion = WorldSettings.Version;
    private readonly SemaphoreSlim _credentialSlots = new(2, 2);

    public async ValueTask HandleAsync(IAppSession connection, GamePackage packet)
    {
        var session = sessions.Find(connection.SessionID);
        if (session == null)
            return;

        await session.RequestGate.WaitAsync();
        try
        {
            if (!ReferenceEquals(sessions.Find(connection.SessionID), session))
                return;

            OnlineReply reply;
            try
            {
                reply = packet.Sequence == 0 || packet.Payload.Length > 2048
                    ? Reply(OnlineCode.BadRequest)
                    : await RouteAsync(connection.SessionID, session, (MessageId)packet.MsgId, packet.Payload);
            }
            catch (InvalidProtocolBufferException)
            {
                reply = Reply(OnlineCode.BadRequest);
            }
            catch (MySqlException ex)
            {
                logger.LogError("数据库操作失败。Message={MessageId} MySqlError={ErrorCode}",
                    packet.MsgId, ex.Number);
                reply = Reply(OnlineCode.StorageUnavailable);
            }
            catch (TimeoutException)
            {
                logger.LogWarning("数据库操作超时。Message={MessageId}", packet.MsgId);
                reply = Reply(OnlineCode.StorageUnavailable);
            }

            var frame = PacketFrames.Encode(packet.MsgId, packet.Sequence, reply);
            await connection.SendAsync(frame.AsMemory());
        }
        finally
        {
            session.RequestGate.Release();
        }
    }

    private async Task<OnlineReply> RouteAsync(
        string connectionId, ControlSessions.Session session, MessageId message, ReadOnlyMemory<byte> payload)
    {
        if (message == MessageId.Hello)
        {
            var version = HelloRequest.Parser.ParseFrom(payload.Span).ProtocolVersion;
            if (version != ProtocolVersion)
                return Reply(OnlineCode.VersionMismatch);
            session.HelloAccepted = true;
            return Reply(OnlineCode.Ok);
        }

        if (!session.HelloAccepted)
            return Reply(OnlineCode.HelloRequired);

        switch (message)
        {
            case MessageId.Register:
            case MessageId.Login:
                if (session.PlayerId != 0)
                    return Reply(OnlineCode.SessionAlreadyActive);
                var credentials = Credentials.Parser.ParseFrom(payload.Span);
                return await AuthenticateAsync(connectionId, session, credentials, message == MessageId.Register);

            case MessageId.GetRoster:
                if (session.PlayerId == 0)
                    return Reply(OnlineCode.Unauthenticated);
                _ = GetRosterRequest.Parser.ParseFrom(payload.Span);
                return new OnlineReply
                {
                    Code = OnlineCode.Ok,
                    ProtocolVersion = ProtocolVersion,
                    Roster = await store.ReadRosterAsync(session.PlayerId)
                };

            case MessageId.GetWorldTicket:
                if (session.PlayerId == 0)
                    return Reply(OnlineCode.Unauthenticated);
                var ticketRequest = GetWorldTicketRequest.Parser.ParseFrom(payload.Span);
                var compatibility = world.CheckCompatibility(ticketRequest.Compatibility);
                if (compatibility != OnlineCode.Ok)
                    return Reply(compatibility);
                var roster = await store.ReadRosterAsync(session.PlayerId);
                var active = roster.Characters.FirstOrDefault(character => character.CharacterId == roster.ActiveCharacterId);
                if (active == null)
                    return Reply(OnlineCode.CharacterNotFound);
                if (!world.SupportsCharacter(active.DefinitionId))
                    return Reply(OnlineCode.WorldCharacterUnsupported);
                var partyLevels = world.PartyActions == null ? null : roster.Characters
                    .Where(role => world.SupportsCharacter(role.DefinitionId))
                    .ToDictionary(role => role.DefinitionId, role => role.Level);
                if (!sessions.TryIssueTicket(connectionId, session, active.DefinitionId, out var ticket, partyLevels,
                    replaceWorld: partyLevels != null && ticketRequest.ReplacePartyAdmission))
                    return Reply(OnlineCode.SessionAlreadyActive);
                var entryReply = Reply(OnlineCode.Ok);
                if (partyLevels != null) entryReply.Roster = roster;
                entryReply.WorldTicket = new WorldTicket
                {
                    Ticket = ticket,
                    Host = WorldSettings.Host,
                    Port = world.Port,
                    RealmId = roster.RealmId,
                    MapId = WorldSettings.MapId,
                    MapRevision = world.MapRevision,
                    ValidForSeconds = ControlSessions.TicketLifetimeSeconds,
                    TickRate = WorldSettings.TickRate,
                    MoveSpeed = world.Actions == null && world.PartyActions == null ? WorldSettings.MoveSpeed : 0,
                    ArenaHalfSize = world.PartyActions?.Bounds.HalfSize ?? WorldSettings.ArenaHalfSize,
                    Mtu = WorldSettings.Mtu,
                    Compatibility = world.CreateCompatibility()
                };
                return entryReply;

            case MessageId.TrainCharacter:
                if (session.PlayerId == 0)
                    return Reply(OnlineCode.Unauthenticated);
                var train = TrainCharacterRequest.Parser.ParseFrom(payload.Span);
                if (train.CharacterId <= 0 || !Guid.TryParseExact(train.OperationId, "N", out var op)
                    || op == Guid.Empty)
                    return Reply(OnlineCode.BadRequest);
                var (code, receipt) = await store.TrainAsync(session.PlayerId, train.CharacterId, op.ToString("N"));
                var result = Reply(code);
                if (receipt != null)
                    result.Training = receipt;
                return result;

            default:
                return Reply(OnlineCode.BadRequest);
        }
    }

    private async Task<OnlineReply> AuthenticateAsync(
        string connectionId, ControlSessions.Session session, Credentials credentials, bool register)
    {
        if (!AccountCredentials.TryNormalize(credentials, out var username))
            return Reply(register ? OnlineCode.BadRequest : OnlineCode.InvalidCredentials);
        if (!await _credentialSlots.WaitAsync(0))
            return Reply(OnlineCode.Busy);

        try
        {
            if (register)
            {
                var salt = AccountCredentials.CreateSalt();
                var hash = await Task.Run(() => AccountCredentials.Hash(credentials.Password, salt));
                return Reply(await store.RegisterAsync(username, salt, hash)
                    ? OnlineCode.Ok : OnlineCode.AccountUnavailable);
            }

            var account = await store.FindAccountAsync(username);
            // 账号不存在时也执行同样的派生运算。
            var saltForCheck = account?.Salt ?? new byte[16];
            var hashForCheck = account?.PasswordHash ?? new byte[32];
            var matches = await Task.Run(() => AccountCredentials.Verify(
                credentials.Password, saltForCheck, hashForCheck));
            if (account == null || !matches)
                return Reply(OnlineCode.InvalidCredentials);

            var playerId = await store.EnsureStarterAsync(account.Id);
            var roster = await store.ReadRosterAsync(playerId);
            if (!sessions.TryBind(connectionId, session, playerId))
                return Reply(OnlineCode.SessionAlreadyActive);

            return new OnlineReply { Code = OnlineCode.Ok, ProtocolVersion = ProtocolVersion, Roster = roster };
        }
        finally
        {
            _credentialSlots.Release();
        }
    }

    private static OnlineReply Reply(OnlineCode code) =>
        new() { Code = code, ProtocolVersion = ProtocolVersion };
}
