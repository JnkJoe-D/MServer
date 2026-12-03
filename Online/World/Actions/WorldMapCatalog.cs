using System.Security.Cryptography;
using System.Text.Json;

namespace MServer.Online;

/// <summary>一张权威地图发布的角色目录和共享试验靶配置。</summary>
internal sealed class WorldMapCatalog
{
    private const string FileName = "world-map-catalog.json";
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed class Manifest
    {
        public required uint MapRevision { get; init; }
        public required int SchemaVersion { get; init; }
        public required int TargetCharacterDefinitionId { get; init; }
        public required RoleEntry[] Roles { get; init; }
    }

    private sealed class RoleEntry
    {
        public required int CharacterDefinitionId { get; init; }
        public required string Payload { get; init; }
        public required string Manifest { get; init; }
        public required string Sha256 { get; init; }
    }

    private readonly IReadOnlyDictionary<int, WorldActionCatalog> _roles;

    private WorldMapCatalog(uint revision, int version, string sha256,
        IReadOnlyDictionary<int, WorldActionCatalog> roles, WorldCombatTargetSpec? target)
    {
        Revision = revision;
        Version = version;
        Sha256 = sha256;
        Target = target;
        _roles = roles;
    }

    public uint Revision { get; }
    public int Version { get; }
    public string Sha256 { get; }
    public WorldCombatTargetSpec? Target { get; }

    public WorldActionCatalog? Find(int characterDefinitionId) => _roles.GetValueOrDefault(characterDefinitionId);

    public static WorldMapCatalog FromSingle(WorldActionCatalog role) =>
        new(WorldSettings.ActionMapRevision, role.Version, role.Sha256,
            new Dictionary<int, WorldActionCatalog> { [role.CharacterDefinitionId] = role }, role.Target);

    public static WorldMapCatalog Load(string directory)
    {
        var bytes = File.ReadAllBytes(Path.Combine(directory, FileName));
        Manifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<Manifest>(bytes, Json)
                ?? throw new InvalidDataException("地图角色清单为空。");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"地图角色清单格式无效，位置 {exception.Path}。", exception);
        }

        if (manifest.MapRevision != WorldSettings.CharacterMapRevision ||
            manifest.SchemaVersion != WorldActionCatalog.CombatSchemaVersion ||
            manifest.Roles is not { Length: > 1 })
            throw new InvalidDataException("地图角色清单的修订、版本或角色数无效。");

        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFileNameWithoutExtension(FileName) };
        var roles = new Dictionary<int, WorldActionCatalog>();
        int previous = 0;
        foreach (var entry in manifest.Roles)
        {
            if (entry == null || entry.CharacterDefinitionId <= previous ||
                !IsFileStem(entry.Payload) || !IsFileStem(entry.Manifest) ||
                !files.Add(entry.Payload) || !files.Add(entry.Manifest))
                throw new InvalidDataException("地图角色清单的角色顺序或包文件名无效。");

            WorldActionCatalog catalog;
            try
            {
                catalog = WorldActionCatalog.Load(File.ReadAllBytes(Path.Combine(directory, entry.Payload + ".json")),
                    File.ReadAllBytes(Path.Combine(directory, entry.Manifest + ".json")), manifest.SchemaVersion);
            }
            catch (IOException exception)
            {
                throw new InvalidDataException($"无法读取角色 {entry.CharacterDefinitionId} 的动作包。{exception.Message}", exception);
            }

            if (catalog.CharacterDefinitionId != entry.CharacterDefinitionId ||
                !catalog.Sha256.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"角色 {entry.CharacterDefinitionId} 的定义或包哈希与地图清单不一致。");

            roles.Add(entry.CharacterDefinitionId, catalog);
            previous = entry.CharacterDefinitionId;
        }

        if (!roles.TryGetValue(manifest.TargetCharacterDefinitionId, out var targetRole) || targetRole.Target == null)
            throw new InvalidDataException("地图清单未指定有效的共享固定靶。");
        if (roles.Values.Any(role => role.Target != targetRole.Target))
            throw new InvalidDataException("各角色包中的固定靶配置与地图指定的共享配置不一致。");

        return new WorldMapCatalog(manifest.MapRevision, manifest.SchemaVersion,
            Convert.ToHexStringLower(SHA256.HashData(bytes)), roles, targetRole.Target);
    }

    private static bool IsFileStem(string? name) =>
        !string.IsNullOrEmpty(name) && char.IsAsciiLetterOrDigit(name[0]) &&
        name.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
}
