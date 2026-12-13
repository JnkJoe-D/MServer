using Game.Online.Protocol;

namespace MServer.Online;

/// <summary>首版联调地图的网络及运动参数。</summary>
internal sealed record WorldSettings(ushort Port, WorldMapCatalog? Actions = null, PartyActionCatalog? PartyActions = null)
{
    public const uint Version = 3;
    public const string Host = "127.0.0.1";
    public const string MapId = "first-plaza";
    public const uint LegacyMapRevision = 1;
    public const uint ActionMapRevision = 3;
    public const uint CharacterMapRevision = 4;
    public const uint PartyMapRevision = 6;
    public const uint PartySchemaVersion = 3;
    public const int PlayerLimit = 8;
    public const int TickRate = WorldActionMotor.TickRate;
    public const int StepUs = WorldActionMotor.StepUs;
    public const long InputLifetimeMs = 250;
    public const int Mtu = 1200;
    public const double PlayerMaxSpeed = 24;
    public double PartyPlayerMaxSpeed { get; init; } = PlayerMaxSpeed;
    public const float MoveSpeed = 5f;
    public const float ArenaHalfSize = 25f;

    public uint MapRevision => PartyActions != null ? PartyMapRevision : Actions?.Revision ?? LegacyMapRevision;

    private uint Schema => PartyActions != null ? PartySchemaVersion : (uint)(Actions?.Version ?? 0);
    private string Hash => PartyActions?.Sha256 ?? Actions?.Sha256 ?? string.Empty;

    public WorldCompatibility CreateCompatibility() => new()
    {
        MapRevision = MapRevision,
        ActionSchemaVersion = Schema,
        ActionSha256 = Hash
    };

    public OnlineCode CheckCompatibility(WorldCompatibility? client)
    {
        if ((client?.MapRevision ?? LegacyMapRevision) != MapRevision)
            return OnlineCode.WorldModeMismatch;

        uint version = client?.ActionSchemaVersion ?? 0;
        string hash = client?.ActionSha256 ?? string.Empty;
        bool matches = version == Schema && hash.Equals(Hash, StringComparison.OrdinalIgnoreCase);
        return matches ? OnlineCode.Ok : OnlineCode.WorldActionDataMismatch;
    }

    public bool SupportsCharacter(int definitionId) => PartyActions?.Supports(definitionId) ?? (Actions == null || Actions.Find(definitionId) != null);

    // 旧模式允许转发的角色动作，以及同一角色上报的最小间隔。
    public static readonly IReadOnlyDictionary<(int CharacterDefinitionId, int ActionId), int>
        ActionRelayMinimumIntervalMs = new Dictionary<(int, int), int> { [(1, 140140)] = 250 };
}
