using System.Security.Cryptography;
using System.Text.Json;

namespace MServer.Online;

/// <summary>本次发布的只读动作图。动作 GUID 可跨角色被引用，各成员的运行状态由队伍实例持有。</summary>
internal sealed class PartyActionCatalog
{
    private readonly Dictionary<int, Role> _roles = new();
    private readonly Dictionary<string, ActionAsset> _assets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonElement> _symbols = new(StringComparer.Ordinal);
    internal readonly record struct Arena(float MinX, float MinZ, float MaxX, float MaxZ)
    {
        internal bool Contains(float x, float z) => x >= MinX && x <= MaxX && z >= MinZ && z <= MaxZ;
        internal float HalfSize => Math.Max(Math.Max(-MinX, MaxX), Math.Max(-MinZ, MaxZ));
    }
    internal Arena Bounds { get; }
    internal JsonElement Enemy => Data.Field("enemy");
    internal string Sha256 { get; }
    internal uint SchemaVersion { get; }
    internal bool HasChainActions { get; }
    internal ulong ChainWindowTicks { get; }
    internal int ChainEnemyScalePermille { get; }
    internal JsonElement Data { get; }
    internal readonly Dictionary<int, JsonElement> Skills;
    internal readonly Dictionary<int, JsonElement> HitEffects;
    internal readonly Dictionary<int, int> DamageElements = new();
    internal readonly bool SeparateEvadeWindow;
    internal readonly Dictionary<int, JsonElement> Buffs;
    internal readonly Dictionary<int, (int Logic, int Group)> BuffConfigs = [];
    internal sealed record Role(string Root, JsonElement Data, HashSet<string> Actions);

    internal sealed class ActionAsset
    {
        internal readonly JsonElement Data;
        internal readonly string Guid;
        internal readonly int Duration;
        internal readonly bool Loop;
        internal readonly JsonElement[] Routes;
        internal readonly JsonElement[] Windows;
        internal readonly PartyHitTimeline Hits;
        internal readonly (int Start, int End)[] SkipWindows;
        internal readonly Dictionary<string, JsonElement> Transitions = new(StringComparer.Ordinal);
        internal ActionAsset(JsonElement data)
        {
            Data = data;
            Hits = new(data);
            Guid = data.GetProperty("guid").GetString()!;
            Duration = data.GetProperty("durationUs").GetInt32();
            Loop = data.GetProperty("loop").GetBoolean();
            if (Duration <= 0 || !System.Guid.TryParseExact(Guid, "N", out _))
                throw new InvalidDataException($"动作的时长或 GUID 无效 {Guid}。");
            Routes = data.GetProperty("routes").EnumerateArray().ToArray();
            Windows = data.GetProperty("clips").EnumerateArray().Where(c => c.Text("type") == "RouteWindowClip").ToArray();
            SkipWindows = data.Items("clips").Where(c => c.Text("type") == "TimelineSkipClip" &&
                c.Field("data").Text("TimeSkipFlag") == "TimelineSkip")
                .Select(c => (c.Number("startUs"), c.Number("endUs"))).ToArray();
            foreach (var transition in data.GetProperty("transitions").EnumerateArray())
            {
                var target = transition.Text("target");
                if (target.Length != 0) Transitions.Add(target, transition);
            }
            ValidateCurve(data.GetProperty("rawMotion"), "rawMotion");
            if (Loop && data.TryGetProperty("loopMotion", out var loopSamples)) ValidateCurve(loopSamples, "loopMotion");
            if (data.TryGetProperty("entryMotion", out var entrySamples)) ValidateCurve(entrySamples, "entryMotion");
        }

        private void ValidateCurve(JsonElement samples, string field)
        {
            if (samples.ValueKind != JsonValueKind.Array || samples.GetArrayLength() < 2)
                throw new InvalidDataException($"动作 {Guid} 的 {field} 缺少起止采样。");
            int last = -1;
            foreach (var sample in samples.EnumerateArray())
            {
                int time = sample.GetProperty("timeUs").GetInt32();
                double x = sample.GetProperty("xMicrounits").GetDouble();
                double z = sample.GetProperty("zMicrounits").GetDouble();
                if (!double.IsFinite(x) || !double.IsFinite(z) || time <= last ||
                    (last == -1 && (time != 0 || x != 0 || z != 0)))
                    throw new InvalidDataException($"动作 {Guid} 的 {field} 时间或位移无效。");
                last = time;
            }
            if (last != Duration) throw new InvalidDataException($"动作 {Guid} 的 {field} 末帧与时长不符。");
        }
    }

    internal static PartyActionCatalog Load(string directory) =>
        new(File.ReadAllBytes(Path.Combine(directory, "world-action-graph.json")));

    internal PartyActionCatalog(byte[] bytes)
    {
        Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 96 });
        Data = document.RootElement.Clone();
        SchemaVersion = Data.GetProperty("schemaVersion").GetUInt32();
        if (SchemaVersion is not (3 or 4)) throw new InvalidDataException("动作图版本不匹配。");
        if (Data.TryGetProperty("arena", out var arena))
        {
            Bounds = new((float)arena.Real("minX"), (float)arena.Real("minZ"),
                (float)arena.Real("maxX"), (float)arena.Real("maxZ"));
            if (!float.IsFinite(Bounds.HalfSize) || Bounds.MinX >= 0 || Bounds.MinZ >= 0 ||
                Bounds.MaxX <= 0 || Bounds.MaxZ <= 0 || Bounds.MaxX - Bounds.MinX <= 2 || Bounds.MaxZ - Bounds.MinZ <= 2)
                throw new InvalidDataException("联机场地边界无效。");
        }
        else
        {
            float old = WorldSettings.ArenaHalfSize;
            Bounds = new(-old, -old, old, old);
        }
        int chainWindowUs = Data.Number("chainWindowUs", 2_400_000);
        ChainEnemyScalePermille = Data.Number("chainEnemyScalePermille", 50);
        if (chainWindowUs <= 0 || ChainEnemyScalePermille is < 1 or > 1000)
            throw new InvalidDataException("连携窗口时长或怪物千分倍率无效。");
        ChainWindowTicks = (ulong)(((long)chainWindowUs + WorldSettings.StepUs - 1) / WorldSettings.StepUs);
        Skills = Data.GetProperty("skills").EnumerateArray().ToDictionary(s => s.GetProperty("id").GetInt32());
        SeparateEvadeWindow = Data.Number("separateEvadeWindow") == 1;
        Buffs = Data.Items("buffs").ToDictionary(b => b.Number("id"));
        if (Data.Field("buffConfigs").ValueKind == JsonValueKind.Array)
        {
            foreach (var config in Data.Items("buffConfigs"))
            {
                int id = config.Number("id"), logic = config.Number("logicBuffId");
                if (id <= 0 || !Buffs.ContainsKey(logic) ||
                    !BuffConfigs.TryAdd(id, (logic, config.Number("exclusiveGroup"))))
                    throw new InvalidDataException($"完整 Buff {id} 重复或缺少逻辑定义 {logic}。");
            }
        }
        else foreach (int id in Buffs.Keys) BuffConfigs.Add(id, (id, 0));
        HitEffects = Data.Items("hitEffects").ToDictionary(s => s.Number("id"));
        foreach (var group in HitEffects.Values)
        {
            // 一次命中只产生一条扣血事件，不能把不同属性或暴击结果合并成一条。
            foreach (var entry in group.Items("effects"))
            {
                if (entry.Number("EffectType") == 1 && entry.Number("EffectTarget") == 1)
                {
                    int element = entry.Number("DamageElement");
                    double buildup = entry.Real("AnomalyBuildup");
                    if (buildup < 0 || (buildup > 0 && element is not (3 or 4)) ||
                        element is < 0 or > 5 || entry.Real("Value") < 0 || entry.Real("DamageBonus") < -1 ||
                        !DamageElements.TryAdd(group.Number("id"), element))
                        throw new InvalidDataException($"命中效果 {group.Number("id")} 的直伤数量或倍率、属性无效。");
                }
                if (entry.Number("TriggerPolicy") is (PartyHitTimeline.OncePerAction or PartyHitTimeline.OncePerStrike) &&
                    (entry.Number("EffectType") != 2 || entry.Number("EffectTarget") != 2))
                    throw new InvalidDataException($"命中效果 {group.Number("id")} 的施放或逐击收益只能用于攻击者属性。");
            }
        }
        foreach (var symbol in Data.GetProperty("symbols").EnumerateArray())
            _symbols.Add(symbol.GetProperty("guid").GetString()!, symbol);
        foreach (var enemy in Enemy.Items("actions")) _assets.Add(enemy.Text("guid"), new ActionAsset(enemy));
        foreach (var role in Data.GetProperty("roles").EnumerateArray())
        {
            int id = role.GetProperty("characterDefinitionId").GetInt32();
            foreach (var kind in new[] { "ParryLight", "ParryHeavy" })
            {
                var parry = role.Field("assistConfig").Field(kind);
                HitStopSpec.From(parry.Real("HitStopDuration"), parry.Real("HitStopScale"));
            }
            var root = role.GetProperty("rootActionGuid").GetString()!;
            var actions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var data in role.GetProperty("actions").EnumerateArray())
            {
                var action = new ActionAsset(data);
                foreach (var clip in data.Items("clips").Where(c => c.Text("type") == "BuffClip"))
                {
                    int configId = clip.Field("data").Number("buffId");
                    if (!BuffConfigs.ContainsKey(configId))
                        throw new InvalidDataException($"角色 {id} 动作 {action.Guid} 引用未发布的完整 Buff {configId}。");
                }
                if (!actions.Add(action.Guid)) throw new InvalidDataException($"角色 {id} 动作重复 {action.Guid}");
                _assets.TryAdd(action.Guid, action);
            }
            if (!actions.Contains(root)) throw new InvalidDataException($"角色 {id} 的根动作未发布。");
            string chain = role.Text("chainAttackActionGuid");
            if (chain.Length != 0)
            {
                if (!actions.Contains(chain) || chain == root || chain == role.Text("quickAidActionGuid") ||
                    Action(chain).Loop || !Skills.TryGetValue(Action(chain).Data.Number("id"), out var skill) ||
                    skill.Items("cost").Any(c => c.Number("attr_id") == 150 && c.Real("amount") != 0))
                    throw new InvalidDataException($"角色 {id} 的连携动作须是本角色已配技能的独立非循环动作，不能消耗喧响。");
                HasChainActions = true;
            }
            _roles.Add(id, new(root, role, actions));
        }
        if (SchemaVersion == 4)
        {
            foreach (var action in _assets.Values)
                foreach (var hit in action.Hits.Samples)
                    if (!hit.DetectionOnly && (hit.EffectId != 0 || hit.IsHeavyHit) && !HitEffects.ContainsKey(hit.EffectId))
                        throw new InvalidDataException($"动作 {action.Guid} 片段 {hit.Clip} 引用了未登记的命中效果 {hit.EffectId}。");
        }
    }

    internal bool Supports(int role) => _roles.ContainsKey(role);
    internal string Root(int role) => _roles[role].Root;
    internal Role Definition(int role) => _roles[role];
    internal bool HasAction(string guid) => _assets.ContainsKey(guid);
    internal ActionAsset Action(string guid) => _assets[guid];
    internal JsonElement Symbol(string guid) => _symbols.GetValueOrDefault(guid);
    internal int DurationUs(int role, string guid) => _assets[guid].Duration;
    internal bool Loop(int role, string guid) => _assets[guid].Loop;
    internal PartyActionAuthority CreateParty(int initialRole, IReadOnlyDictionary<int, int> levels) => new(this, initialRole, levels);
}

internal static class PartyGraphFields
{
    internal static JsonElement Field(this JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;
    internal static string Text(this JsonElement obj, string key) =>
        obj.Field(key) is { ValueKind: JsonValueKind.String } value ? value.GetString()! : "";
    internal static int Number(this JsonElement obj, string key, int fallback = 0) =>
        obj.Field(key) is { ValueKind: JsonValueKind.Number } value ? value.GetInt32() : fallback;
    internal static double Real(this JsonElement obj, string key, double fallback = 0) =>
        obj.Field(key) is { ValueKind: JsonValueKind.Number } value ? value.GetDouble() : fallback;
    internal static bool Flag(this JsonElement obj, string key) => obj.Field(key).ValueKind == JsonValueKind.True;
    internal static IEnumerable<JsonElement> Items(this JsonElement obj, string key) =>
        obj.Field(key) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];
}
