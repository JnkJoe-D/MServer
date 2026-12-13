using System.Numerics;
using System.Text.Json;
using Game.Online.Protocol;

namespace MServer.Online;

/// <summary>权威检测轮次与命中后的连击次数独立。从发布数据预编译，播放实例只保存本次已经命中的轮次。</summary>
internal sealed class PartyHitTimeline
{
    internal sealed record Sample(string Clip, int Round, int Hit, int Time, JsonElement Detect,
        JsonElement Scope, Vector3 Anchor, int Limit, int HitDirectionMode, Vector2 CustomHitDirection);
    internal IReadOnlyList<Sample> Samples { get; }
    internal PartyHitTimeline(JsonElement action)
    {
        var list = new List<Sample>();
        var anchors = action.Items("hitAnchors").ToDictionary(x => x.Text("clipId"));
        foreach (var clip in action.Items("clips").Where(c => c.Text("type") == "HitClip"))
        {
            string id = clip.Text("clipId");
            var scope = clip.Field("data").Field("hitBoxScope");
            var policy = clip.Field("data").Field("attackPolicy");
            if (scope.Field("shape").Number("shapeType") is not (1 or 3) || scope.Number("hitBoxFollowMode") != 1 ||
                Vec(scope.Field("rotationOffset")) != Vector3.Zero)
                throw new InvalidDataException($"命中片段 {id} 的形状或跟随模式尚未发布。");
            int start = clip.Number("startUs"), duration = clip.Number("endUs") - start;
            int count = policy.Number("detectFrequency") == 0 ? 1 : policy.Number("times");
            var detects = policy.Items("detects").ToArray();
            var direction = Vec(policy.Field("customHitDirection"));
            var offsets = anchors.GetValueOrDefault(id).Items("samples").ToArray();
            if (scope.Number("bindPoint") != 0 && offsets.Length == 0)
                throw new InvalidDataException($"命中片段 {id} 缺少骨骼取样。");
            for (int round = 0; round < count && detects.Length > 0; round++)
            {
                int time = start + (int)((long)duration * round / count);
                var detect = detects[Math.Min(round, detects.Length - 1)];
                var offset = Vec(scope.Field("positionOffset")) + BoneAt(offsets, time);
                int hits = detect.Number("hitMode") == 1 && detect.Real("multiHitDuration") > 0 ?
                    Math.Max(1, detect.Number("multiHitCount")) : 1;
                for (int i = 0; i < hits; i++)
                    list.Add(new(id, round, i, time + (int)Math.Round(1e6 * i * detect.Real("multiHitDuration") / hits),
                        detect, scope, offset, policy.Number("maxHitTargets"), policy.Number("hitDirectionMode"),
                        new Vector2(direction.X, direction.Y)));
            }
        }
        Samples = list.OrderBy(s => s.Time).ToArray();
    }

    // 与 Luban EffectTriggerPolicy 一致。通过防御和概率检查后再登记收益。
    internal const int OncePerAction = 4;
    internal const int OncePerStrike = 5;

    internal static bool Applies(JsonElement effect, int index) =>
        (index == 0 || effect.Number("TriggerPolicy") != 2) && effect.Real("Chance") > 0 &&
        (effect.Real("Chance") >= 1 || Random.Shared.NextDouble() < effect.Real("Chance"));
    internal static double Damage(double attack, JsonElement entry, double defense, double excess = 0) =>
        Math.Max(1, attack * entry.Real("Value") - defense) * (1 + excess * .01);

    internal static Vector3 Vec(JsonElement value) => new((float)value.Real("x"), (float)value.Real("y"), (float)value.Real("z"));
    private static Vector3 BoneAt(JsonElement[] points, int time)
    {
        if (points.Length == 0) return default;
        int i = Array.FindIndex(points, p => p.Number("timeUs") >= time);
        if (i < 0) return Vec(points[^1].Field("position"));
        var next = Vec(points[i].Field("position"));
        if (i == 0) return next;
        var previous = points[i-1];
        return Vector3.Lerp(Vec(previous.Field("position")), next,
            (float)(time - previous.Number("timeUs")) / (points[i].Number("timeUs") - previous.Number("timeUs")));
    }
}

internal interface IPartyCombatTarget
{
    WorldCombatTarget Describe();
    double? Distance(float x, float z, bool locked);
    bool Overlaps(float x, float z, float yaw, float initialYaw, PartyHitTimeline.Sample sample);
    void Apply(long entity, int role, ulong instance, int actionId, PartyHitTimeline.Sample sample,
        ulong tick, int offset, PartyActionAuthority authority, Vector2 towardsSource);
}

internal sealed class PartyCombatTarget : IPartyCombatTarget
{
    private readonly PartyActionCatalog _catalog;
    private readonly WorldCombatTarget _state;
    private readonly double _defense;
    internal static PartyCombatTarget? Create(PartyActionCatalog? catalog) =>
        catalog?.Data.Field("target").ValueKind == JsonValueKind.Object ? new(catalog) : null;

    private PartyCombatTarget(PartyActionCatalog catalog)
    {
        _catalog = catalog;
        var config = catalog.Data.GetProperty("target");
        var center = PartyHitTimeline.Vec(config.GetProperty("Center"));
        _state = new() { EntityId = long.MaxValue, X = center.X, Y = center.Y, Z = center.Z,
            Radius = (float)config.Real("Radius"), HalfHeight = (float)config.Real("HalfHeight"),
            Hp = config.Number("Health"), MaxHp = config.Number("Health") };
        _defense = config.Real("Defense");
        if (_state.Hp <= 0 || _state.HalfHeight <= 0 || _state.Radius <= 0)
            throw new InvalidDataException("训练目标必须有有效的生命、半径和高度。");
    }

    internal event Action<WorldCombatHit>? Hit;
    public WorldCombatTarget Describe() => _state.Clone();
    public double? Distance(float x, float z, bool locked)
    {
        var cfg = _catalog.Data.Field("lockConfig");
        double range = cfg.Real("LockRadius");
        if (locked) range = Math.Max(range, cfg.Real("LoseRadius"));
        double distance = double.Hypot(x - _state.X, z - _state.Z);
        return _state.Hp > 0 && distance <= range ? double.Hypot(distance, _state.Y) : null;
    }

    public bool Overlaps(float x, float z, float yaw, float initialYaw, PartyHitTimeline.Sample sample)
    {
        return _state.Hp > 0 && OverlapsBody(_state, x, z, yaw, initialYaw, sample);
    }

    internal static bool OverlapsBody(WorldCombatTarget body, float x, float z, float yaw, float initialYaw,
        PartyHitTimeline.Sample sample)
    {
        var shape = sample.Scope.Field("shape");
        var (sin, cos) = Math.SinCos(yaw * Math.PI / 180);
        var o = sample.Anchor;
        double dx = body.X - (x + o.X*cos + o.Z*sin), dz = body.Z - (z - o.X*sin + o.Z*cos);
        if (shape.Number("shapeType") == 1)
        {
            var size = PartyHitTimeline.Vec(shape.Field("size")) / 2;
            var (boxSin, boxCos) = Math.SinCos(initialYaw * Math.PI / 180);
            double side = Math.Max(0, Math.Abs(dx * boxCos - dz * boxSin) - size.X);
            double forward = Math.Max(0, Math.Abs(dx * boxSin + dz * boxCos) - size.Z);
            return Math.Abs(body.Y - o.Y) <= size.Y + body.HalfHeight && double.Hypot(side,forward) <= body.Radius;
        }
        if (Math.Abs(body.Y - o.Y) > body.HalfHeight + shape.Real("height") / 2) return false;
        double distance = double.Hypot(dx,dz);
        if (distance > body.Radius + shape.Real("radius")) return false;
        if (distance <= body.Radius) return true;
        var (fwdX, fwdZ) = Math.SinCos(initialYaw * Math.PI / 180);
        double angle = Math.Acos(Math.Clamp((fwdX * dx + fwdZ * dz) / distance, -1, 1));
        return angle - Math.Asin(body.Radius / distance) <= shape.Real("angle") * Math.PI / 360;
    }

    public void Apply(long entity, int role, ulong instance, int actionId, PartyHitTimeline.Sample sample,
        ulong tick, int offset, PartyActionAuthority authority, Vector2 towardsSource)
    {
        if (_state.Hp <= 0) return;
        int effectId = sample.Detect.Number("hitEffectId");
        if (!_catalog.HitEffects.TryGetValue(effectId, out var data)) return;
        float before = _state.Hp;
        foreach (var e in data.Items("effects"))
        {
            if (!PartyHitTimeline.Applies(e, sample.Hit)) continue;
            int type = e.Number("EffectType"), target = e.Number("EffectTarget");
            if (type == 1 && target == 1)
            {
                double attack = authority.Stats(role).Attack;
                _state.Hp = Math.Max(0, _state.Hp - (float)PartyHitTimeline.Damage(attack, e, _defense, authority.VoltageExcess(role, effectId)));
            }
            if (type == 2 && target == 2) authority.ApplyHitResource(role, instance, e, sample.Clip, sample.Round, sample.Hit);
        }
        if (before <= _state.Hp) return;
        Hit?.Invoke(new() { TargetEntityId = _state.EntityId, TargetRevision = ++_state.Revision, RemainingHp = _state.Hp,
            Damage = before - _state.Hp, AttackerEntityId = entity, ActionInstance = instance, ActionId = actionId,
            HitEffectId = effectId, ClipId = sample.Clip, Tick = tick, OffsetUs = (uint)offset });
    }
}
