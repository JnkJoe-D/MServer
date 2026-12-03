
global using Game.Online.Motion;

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace MServer.Online;

/// <summary>装载和验证一次，由试点世界的所有角色共享动作配置。</summary>
internal sealed class WorldActionCatalog
{
    public const int SchemaVersion = 1;
    public const int CombatSchemaVersion = 2;
    public const int SampleRate = WorldActionMotor.SampleRate;
    private const string BlendBasis = "fullyWeightedSource";
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers = { type =>
            {
                if (type.Type.Namespace != typeof(WorldActionDefinition).Namespace) return;
                foreach (var property in type.Properties)
                    if (property.Set != null)
                        property.IsRequired = (type.Type, property.Name) switch
                        {
                            (var model, "automatic" or "buffered") when model == typeof(WorldActionWindow) => false,
                            (var model, "requiresEvadeReleased" or "turnAroundAngle" or "requiresRawInput" or "requiresResidualInput")
                                when model == typeof(WorldActionRoute) => false,
                            (var model, "faceMoveOnEnterUntilUs" or "perfectEvadeWindows" or "turnStartUs" or "turnEndUs" or "stopAtObstacle")
                                when model == typeof(WorldActionDefinition) => false,
                            _ => true
                        };
            } }
        },
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) }
    };

    private sealed class Manifest
    {
        public required int SchemaVersion { get; init; }
        public required int ActionCount { get; init; }
        public required string Sha256 { get; init; }
        public required string ExporterVersion { get; init; }
        public required string TransitionSampleBasis { get; init; }
    }

    private sealed class Data
    {
        public required int SchemaVersion { get; init; }
        public required int SampleRate { get; init; }
        public required int CharacterDefinitionId { get; init; }
        public required int RootActionId { get; init; }
        public required int ShortMoveThresholdUs { get; init; }
        public float MoveDecelerationSeconds { get; init; }
        public float ResidualDurationSeconds { get; init; }
        public required WorldActionDefinition[] Actions { get; init; }
        public WorldStrikeSpec? Strike { get; init; }
        public WorldCombatAttackSpec[]? Attacks { get; init; }
        public WorldCombatTargetSpec? Target { get; init; }
    }

    private readonly Dictionary<int, WorldActionDefinition> _byId;

    private WorldActionCatalog(Data data, Dictionary<int, WorldActionDefinition> byId,
        Dictionary<int, WorldCombatAttackSpec> attacks, string sha256)
    {
        Version = data.SchemaVersion;
        Attacks = attacks;
        RequiresAttackInstance = data.Attacks != null;
        SupportsEvade = byId.Values.Any(action => action.Routes.Any(route => route.Trigger == WorldActionTrigger.EvadeStarted));
        Target = data.Target;
        CharacterDefinitionId = data.CharacterDefinitionId;
        Root = byId[data.RootActionId];
        ShortMoveThresholdUs = data.ShortMoveThresholdUs;
        MoveDecelerationSeconds = data.MoveDecelerationSeconds;
        ResidualDurationSeconds = data.ResidualDurationSeconds;
        Sha256 = sha256;
        _byId = byId;
    }

    public int Version { get; }
    public IReadOnlyDictionary<int, WorldCombatAttackSpec> Attacks { get; }
    public bool RequiresAttackInstance { get; }
    public bool SupportsEvade { get; }
    public WorldCombatTargetSpec? Target { get; }
    public int CharacterDefinitionId { get; }
    public WorldActionDefinition Root { get; }
    public int ShortMoveThresholdUs { get; }
    public float MoveDecelerationSeconds { get; }
    public float ResidualDurationSeconds { get; }
    public string Sha256 { get; }
    public IReadOnlyDictionary<int, WorldActionDefinition> Definitions => _byId;

    public static WorldActionCatalog Load(string directory, bool includeCombat = false) => Load(
        File.ReadAllBytes(Path.Combine(directory, includeCombat ? "world-actions-v2.json" : "world-actions-v1.json")),
        File.ReadAllBytes(Path.Combine(directory, includeCombat ? "world-combat-manifest.json" : "world-actions-manifest.json")),
        includeCombat ? CombatSchemaVersion : SchemaVersion);

    internal static WorldActionCatalog Load(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> manifestBytes,
        int expectedVersion = SchemaVersion)
    {
        var manifest = Read<Manifest>(manifestBytes, "动作清单");
        CheckVersion(manifest.SchemaVersion, expectedVersion, "清单");
        var hash = Convert.ToHexStringLower(SHA256.HashData(payload));
        if (!hash.Equals(manifest.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("动作数据 SHA-256 与清单不一致。");
        if (manifest.TransitionSampleBasis != BlendBasis || string.IsNullOrWhiteSpace(manifest.ExporterVersion))
            throw new InvalidDataException("动作清单缺少有效的导出器版本或过渡采样基准。");

        var data = Read<Data>(payload, "动作数据");
        CheckVersion(data.SchemaVersion, expectedVersion, "数据");
        if (data.Actions == null || data.Actions.Length == 0 || data.Actions.Length != manifest.ActionCount ||
            data.SampleRate != SampleRate || data.CharacterDefinitionId <= 0 || data.ShortMoveThresholdUs <= 0 ||
            !float.IsFinite(data.MoveDecelerationSeconds) || data.MoveDecelerationSeconds < 0f ||
            !float.IsFinite(data.ResidualDurationSeconds) || data.ResidualDurationSeconds < 0f)
            throw new InvalidDataException("动作数量、采样率、角色定义或移动输入参数无效。");

        var byId = new Dictionary<int, WorldActionDefinition>();
        foreach (var action in data.Actions)
        {
            if (action == null || action.ActionId <= 0 || !byId.TryAdd(action.ActionId, action))
                throw new InvalidDataException($"动作 ID 缺失或重复（{action?.ActionId}）。");
        }

        if (!byId.TryGetValue(data.RootActionId, out var root) || !root.Loop && root.CompleteActionId != root.ActionId)
            throw new InvalidDataException($"根动作 {data.RootActionId} 缺失或无法续播。");
        var attacks = ReadAttacks(data, expectedVersion);
        foreach (var action in data.Actions)
            ValidateAction(action, root, byId, attacks);
        foreach (var action in data.Actions)
            foreach (var edge in action.Transitions)
                if (edge.EntryUs >= byId[edge.TargetActionId].CompletionBoundaryUs)
                    throw Invalid(action, $"到 {edge.TargetActionId} 的切入点已到达目标完成边界。");
        if (expectedVersion == CombatSchemaVersion)
            ValidateCombat(data.Target, byId, attacks);
        return new WorldActionCatalog(data, byId, attacks, hash);
    }

    private static T Read<T>(ReadOnlySpan<byte> bytes, string label) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(bytes, Json)
                ?? throw new InvalidDataException($"{label}为空。");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"{label}格式无效，位置 {exception.Path}。", exception);
        }
    }

    private static void CheckVersion(int actual, int expected, string location)
    {
        if (actual != expected)
            throw new InvalidDataException($"动作{location}版本 {actual} 无法读取，要求 {expected}。");
    }

    private static void ValidateAction(WorldActionDefinition action, WorldActionDefinition root,
        Dictionary<int, WorldActionDefinition> byId, IReadOnlyDictionary<int, WorldCombatAttackSpec> attacks)
    {
        if (action.DurationUs <= 0 || action.AnimationDurationUs <= 0 ||
            (long)action.DurationUs - action.AnimationDurationUs > 1 ||
            action.Loop && Math.Abs((long)action.DurationUs - action.AnimationDurationUs) > 1 ||
            action.Loop != action.AnimationLoop || action.AnimationOffsetUs != 0 ||
            action.FilterEndUs <= 0 || action.FilterEndUs > action.DurationUs ||
            action.TurnWithMoveDirection && (!double.IsFinite(action.TurnSpeed) || action.TurnSpeed <= 0) ||
            action.FaceMoveOnEnterUntilUs < 0 || action.FaceMoveOnEnterUntilUs > action.DurationUs ||
            (!action.TurnWithMoveDirection && (action.TurnStartUs != 0 || action.TurnEndUs != 0)) ||
            action.TurnWithMoveDirection && (action.TurnStartUs < action.FaceMoveOnEnterUntilUs ||
                action.ContinuousTurnEndUs <= action.TurnStartUs || action.ContinuousTurnEndUs > action.DurationUs ||
                action.TurnEndUs < 0 || (action.TurnStartUs != 0 && action.TurnEndUs == 0)) ||
            action.PerfectEvadeWindows == null ||
            action.PerfectEvadeWindows.Any(window => window.StartUs < 0 ||
                window.EndUs <= window.StartUs || window.EndUs > action.DurationUs) ||
            action.Loop && action.CompleteActionId != 0 ||
            action.Windows == null || action.Routes == null || action.Transitions == null)
            throw Invalid(action, "时长、循环、过滤、转向或动作引用无效。");

        var windowTags = new HashSet<(bool Automatic, bool Buffered, string Tag)>();
        foreach (var window in action.Windows)
        {
            if (window == null || string.IsNullOrWhiteSpace(window.Tag) ||
                window.StartUs < 0 || window.EndUs <= window.StartUs || window.EndUs > action.DurationUs ||
                (window.Buffered && (window.Automatic || !attacks.ContainsKey(action.ActionId))))
                throw Invalid(action, $"窗口 {window?.Tag} 的类型或区间无效。");
            windowTags.Add((window.Automatic, window.Buffered, window.Tag));
        }

        var orders = new HashSet<int>();
        var targets = new HashSet<int>();
        foreach (var route in action.Routes)
        {
            if (route == null || route.Order < 0 || !orders.Add(route.Order) ||
                !windowTags.Contains((route.Trigger == WorldActionTrigger.Automatic,
                    route.Trigger == WorldActionTrigger.LightAttackBuffered, route.Window)) ||
                (route.RequiresEvadeReleased && route.Trigger != WorldActionTrigger.MoveHeld) ||
                (route.Trigger == WorldActionTrigger.MoveTurnAround
                    ? !(route.TurnAroundAngle >= 60f && route.TurnAroundAngle <= 180f)
                    : route.TurnAroundAngle != 0f || route.RequiresRawInput || route.RequiresResidualInput) ||
                !SupportsRouteCondition(route, attacks))
                throw Invalid(action, $"路由 {route?.Order} 的窗口或条件无效。");
            targets.Add(route.TargetActionId);
        }

        if (action.CompleteActionId != 0) targets.Add(action.CompleteActionId);
        // 非循环根动作完成后重新开实例，持续窗口仍须切向其它动作。
        if (action.CompleteActionId == action.ActionId && action != root ||
            action.Routes.Any(route => route.TargetActionId == action.ActionId &&
                route.Trigger is WorldActionTrigger.MoveHeld or WorldActionTrigger.Automatic))
            throw Invalid(action, "只有根动作可完成后自切，持续触发必须切向其它动作。");
        foreach (var edge in action.Transitions)
        {
            if (edge == null || !targets.Remove(edge.TargetActionId) ||
                !byId.TryGetValue(edge.TargetActionId, out var target))
                throw Invalid(action, $"过渡目标 {edge?.TargetActionId} 无效或重复。");
            ValidateTransition(action, target, edge);
        }
        if (targets.Count != 0)
            throw Invalid(action, $"缺少过渡到 {string.Join(", ", targets.Order())} 的配置。");
        ValidateCurve(action, action.RawMotion, action.AnimationDurationUs, "原始根运动", 0);

        // 加载时确定裁决顺序，运行时只找第一条有效路由。
        action.SortRoutes();
    }

    private static bool SupportsRouteCondition(WorldActionRoute route,
        IReadOnlyDictionary<int, WorldCombatAttackSpec> attacks) =>
        route.Trigger switch
        {
            WorldActionTrigger.LightAttackStarted or WorldActionTrigger.LightAttackBuffered =>
                attacks.ContainsKey(route.TargetActionId) && !route.RequiresPressed && !route.RequiresShortActionTime,
            WorldActionTrigger.LostRawMove or WorldActionTrigger.LostMove => !route.RequiresPressed,
            WorldActionTrigger.Automatic or WorldActionTrigger.EvadeStarted => !route.RequiresShortActionTime,
            WorldActionTrigger.MoveStarted or WorldActionTrigger.MoveHeld or WorldActionTrigger.MoveTurnAround or
                WorldActionTrigger.MovePerformed or WorldActionTrigger.MoveHoldPerformed =>
                route.RequiresPressed && !route.RequiresShortActionTime,
            _ => false
        };

    private static Dictionary<int, WorldCombatAttackSpec> ReadAttacks(Data data, int expectedVersion)
    {
        var attacks = new Dictionary<int, WorldCombatAttackSpec>();
        if (expectedVersion != CombatSchemaVersion)
        {
            if (data.Strike != null || data.Attacks != null || data.Target != null)
                throw new InvalidDataException("走路数据包含未声明的战斗配置。");
            return attacks;
        }

        if (data.Strike is { } legacy && data.Attacks == null)
        {
            var hit = new WorldCombatHitSpec(legacy.ClipId, legacy.SampleUs, legacy.Radius, legacy.Height,
                legacy.Angle, legacy.OffsetY, legacy.HitEffectId, legacy.DamageMultiplier);
            attacks.Add(legacy.ActionId, new(legacy.ActionId, legacy.TurnEndUs, [hit]));
        }
        else if (data.Strike == null && data.Attacks is { Length: > 0 })
        {
            foreach (var attack in data.Attacks)
                if (attack == null || !attacks.TryAdd(attack.ActionId, attack))
                    throw new InvalidDataException($"战斗动作 ID 缺失或重复（{attack?.ActionId}）。");
        }
        else throw new InvalidDataException("战斗数据需要唯一的攻击配置来源。");
        return attacks;
    }

    private static void ValidateCombat(WorldCombatTargetSpec? target, Dictionary<int, WorldActionDefinition> byId,
        IReadOnlyDictionary<int, WorldCombatAttackSpec> attacks)
    {
        if (target == null || !float.IsFinite(target.X) || !float.IsFinite(target.Y) || !float.IsFinite(target.Z) ||
            Math.Abs(target.X) > WorldSettings.ArenaHalfSize || Math.Abs(target.Z) > WorldSettings.ArenaHalfSize ||
            target.Hp <= 0 || !Positive(target.Radius) || !Positive(target.HalfHeight) || !Positive(target.AimRange) ||
            !Positive(target.AttackerAttack) || !double.IsFinite(target.Defense) || target.Defense < 0)
            throw new InvalidDataException("固定靶的位置、尺寸或属性无效。");

        foreach (var attack in attacks.Values)
        {
            if (!byId.TryGetValue(attack.ActionId, out var action) || action.Loop ||
                attack.TurnEndUs <= 0 || attack.TurnEndUs > action.CompletionBoundaryUs ||
                attack.Hits is not { Length: > 0 })
                throw new InvalidDataException($"攻击动作 {attack.ActionId} 的转向时间或命中配置无效。");

            int previousUs = 0;
            var clips = new HashSet<Guid>();
            foreach (var hit in attack.Hits)
            {
                if (hit == null || hit.SampleUs <= previousUs || hit.SampleUs >= action.CompletionBoundaryUs ||
                    !Guid.TryParse(hit.ClipId, out var clip) || !clips.Add(clip) || hit.HitEffectId <= 0 ||
                    !Positive(hit.Radius) || !Positive(hit.Height) || !Positive(hit.Angle) || hit.Angle > 360 ||
                    !double.IsFinite(hit.OffsetY) || !Positive(hit.DamageMultiplier))
                    throw Invalid(action, "命中片段的形状、采样边界或伤害配置无效。");
                previousUs = hit.SampleUs;
            }
            if (action.Windows.Any(window => window.Buffered && window.EndUs > action.CompletionBoundaryUs))
                throw Invalid(action, "缓冲窗口超出动作的完成边界。");
            action.CombatTiming = (attack.TurnEndUs, attack.Hits.Select(hit => hit.SampleUs).ToArray());
        }

        foreach (var origin in byId.Values)
            foreach (var edge in origin.Transitions)
                if (attacks.TryGetValue(edge.TargetActionId, out var attack) &&
                    edge.EntryUs >= attack.Hits[0].SampleUs)
                    throw Invalid(origin, "攻击切入点必须早于首次权威命中。");
    }

    private static bool Positive(double value) => value > 0 && double.IsFinite(value);

    private static void ValidateTransition(WorldActionDefinition action, WorldActionDefinition target, WorldActionTransition edge)
    {
        string label = $"到 {edge.TargetActionId} 的过渡";
        if (edge.EntryUs < 0 || edge.EntryUs >= target.DurationUs || edge.BlendUs < 0 ||
            edge.CompletionExitUs != -1 && (edge.TargetActionId != action.CompleteActionId ||
                edge.CompletionExitUs <= 0 || edge.CompletionExitUs > action.DurationUs) ||
            edge.Samples == null || (edge.BlendUs == 0) != (edge.Samples.Length == 0))
            throw Invalid(action, $"{label}的时序或样本无效。");

        int previous = -1;
        foreach (var curve in edge.Samples)
        {
            if (curve == null || curve.SourcePhaseUs <= previous || previous == -1 && curve.SourcePhaseUs != 0)
                throw Invalid(action, $"{label}的源相位未按顺序排列。");
            ValidateCurve(action, curve.Motion, edge.BlendUs, label, edge.EntryUs);
            previous = curve.SourcePhaseUs;
        }
        int end = edge.CompletionExitUs == -1 ? action.DurationUs : edge.CompletionExitUs;
        if (edge.BlendUs > 0 && previous != end)
            throw Invalid(action, $"{label}的样本未覆盖源动作的有效相位。");
    }

    private static void ValidateCurve(WorldActionDefinition action, WorldMotionSample[] samples, int endUs,
        string label, int animationStartUs)
    {
        if (samples is not { Length: >= 2 } || samples[0].TimeUs != 0 || samples[^1].TimeUs != endUs ||
            samples[0].AnimationTimeUs != animationStartUs ||
            samples[0].XMicrounits != 0 || samples[0].ZMicrounits != 0 || samples[0].YawMilliDegrees != 0)
            throw Invalid(action, $"{label}缺少完整的零点和结束样本。");

        for (int i = 1; i < samples.Length; i++)
            if (samples[i].TimeUs <= samples[i - 1].TimeUs ||
                samples[i].AnimationTimeUs < samples[i - 1].AnimationTimeUs)
                throw Invalid(action, $"{label}的样本时间无效，索引 {i}。");
    }

    private static InvalidDataException Invalid(WorldActionDefinition action, string detail) =>
        new($"动作 {action.ActionId}：{detail}");
}
