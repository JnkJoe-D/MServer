using System.Numerics;
using System.Text.Json;
using Game.Online.Protocol;

namespace MServer.Online;

internal readonly record struct HitStopSpec(int DurationUs, float Scale)
{
    internal static HitStopSpec Strike(JsonElement strike) => strike.Flag("enableHitStop")
        ? From(strike.Real("hitStopDuration"), strike.Real("hitStopScale")) : default;

    internal static HitStopSpec From(double seconds, double scale)
    {
        if (!double.IsFinite(seconds) || seconds < 0 || seconds * 1e6 > int.MaxValue ||
            !double.IsFinite(scale) || scale < 0 || scale > 1)
            throw new InvalidDataException($"顿帧时间或倍率无效：{seconds}s × {scale}");
        return scale >= 1 ? default : new((int)Math.Round(seconds * 1e6), (float)scale);
    }
}

// 世界时间倒计时。同一对象重叠时取最慢倍率，按各自到期时刻分段，避免短顿帧被整 Tick 吞掉。
internal sealed class HitStopClock
{
    private readonly List<HitStopSpec> _active = [];
    internal void Add(HitStopSpec stop)
    {
        if (stop.DurationUs > 0) _active.Add(stop);
    }

    // 预警已经发出时，按尚未结束的顿帧重算撞击时刻，不改变实际倒计时。
    internal long RealDuration(long actionUs)
    {
        if (actionUs <= 0) return 0;
        int elapsed = 0;
        double left = actionUs;
        while (true)
        {
            int next = int.MaxValue;
            float scale = 1;
            foreach (var stop in _active)
            {
                if (stop.DurationUs <= elapsed) continue;
                next = Math.Min(next, stop.DurationUs);
                scale = Math.Min(scale, stop.Scale);
            }
            if (scale >= 1) return elapsed + (long)Math.Round(left);
            double progress = (next - elapsed) * (double)scale;
            if (left <= progress) return elapsed + (long)Math.Round(left / scale);
            left -= progress;
            elapsed = next;
        }
    }

    internal long Advance(long realUs, long actionUs)
    {
        if (_active.Count == 0 || realUs <= 0) return actionUs;
        long remaining = realUs;
        double lost = 0;
        while (remaining > 0 && _active.Count > 0)
        {
            long part = remaining;
            float scale = 1;
            foreach (var stop in _active)
            {
                part = Math.Min(part, stop.DurationUs);
                scale = Math.Min(scale, stop.Scale);
            }
            lost += part * (1d - scale);
            remaining -= part;
            for (int i = _active.Count - 1; i >= 0; i--)
            {
                var stop = _active[i];
                int left = stop.DurationUs - (int)part;
                if (left <= 0) _active.RemoveAt(i);
                else _active[i] = stop with { DurationUs = left };
            }
        }
        return actionUs - (long)Math.Round(lost * actionUs / realUs);
    }
}

/// <summary>权威检测轮次与命中后的连击次数独立。从发布数据预编译，播放实例只保存本次已经命中的轮次。</summary>
internal sealed class PartyHitTimeline
{
    internal sealed record Sample(string Clip, int Round, int Hit, int Time, int EffectId,
        JsonElement Scope, Vector3 Anchor, int Limit, int HitDirectionMode, Vector2 CustomHitDirection)
    {
        internal bool StartsRound { get; init; }
        internal int SortMode { get; init; }
        internal bool AllowRole { get; init; } = true;
        internal bool AllowEnemy { get; init; } = true;
        internal bool DetectionOnly => Hit < 0;
        internal bool IsHeavyHit { get; init; }
        internal HitStopSpec Stop { get; init; }
    }
    internal IReadOnlyList<Sample> Samples { get; }
    internal const int TravelPath = 5;
    internal readonly Dictionary<string, int> PathStarts = new();
    internal PartyHitTimeline(JsonElement action)
    {
        var list = new List<Sample>();
        var anchors = action.Items("hitAnchors").ToDictionary(x => (x.Text("clipId"), x.Number("round")));
        foreach (var clip in action.Items("clips").Where(c => c.Text("type") == "HitClip"))
        {
            string id = clip.Text("clipId");
            var data = clip.Field("data");
            if (data.Field("rounds").ValueKind == JsonValueKind.Array)
            {
                int index = 0;
                foreach (var row in data.Items("rounds"))
                {
                    AddRound(clip, row, index, anchors.GetValueOrDefault((id, index)));
                    index++;
                }
                if (index == 0) throw new InvalidDataException($"命中片段 {id} 缺少检测。");
                continue;
            }
            // 兼容 v3 动作图。新版的每次命中都已经独立解析。
            bool heavyFinisher = data.Flag("heavyFinisher");
            var scope = clip.Field("data").Field("hitBoxScope");
            var policy = clip.Field("data").Field("attackPolicy");
            if (scope.Field("shape").Number("shapeType") is not (1 or 3) || scope.Number("hitBoxFollowMode") != 1 ||
                Vec(scope.Field("rotationOffset")) != Vector3.Zero)
                throw new InvalidDataException($"命中片段 {id} 的形状或跟随模式尚未发布。");
            int start = clip.Number("startUs"), duration = clip.Number("endUs") - start;
            int count = policy.Number("detectFrequency") == 0 ? 1 : policy.Number("times");
            var detects = policy.Items("detects").ToArray();
            var direction = Vec(policy.Field("customHitDirection"));
            var offsets = anchors.GetValueOrDefault((id, 0)).Items("samples").ToArray();
            if (scope.Number("bindPoint") != 0 && offsets.Length == 0)
                throw new InvalidDataException($"命中片段 {id} 缺少骨骼取样。");
            for (int round = 0; round < count && detects.Length > 0; round++)
            {
                int time = start + (int)((long)duration * round / count);
                var detect = detects[Math.Min(round, detects.Length - 1)];
                var offset = Vec(scope.Field("positionOffset")) + BoneAt(offsets, time);
                int hits = detect.Number("hitMode") == 1 && detect.Real("multiHitDuration") > 0 ?
                    Math.Max(1, detect.Number("multiHitCount")) : 1;
                int effectId = detect.Number("hitEffectId");
                int lastId = detect.Number("lastHitEffectId");
                for (int i = 0; i < hits; i++)
                    list.Add(new(id, round, i, time + (int)Math.Round(1e6 * i * detect.Real("multiHitDuration") / hits),
                        hits > 1 && i == hits - 1 && lastId > 0 ? lastId : effectId,
                        scope, offset, policy.Number("maxHitTargets"), policy.Number("hitDirectionMode"),
                        new Vector2(direction.X, direction.Y))
                    {
                        // 以配置轮次和子击为准。末击挥空不把资格让给前面的命中。
                        StartsRound = i == 0,
                        Stop = HitStopSpec.Strike(detect),
                        IsHeavyHit = heavyFinisher && round == count - 1 && i == hits - 1
                    });
            }
        }
        Samples = list.OrderBy(s => s.Time).ToArray();

        void AddRound(JsonElement clip, JsonElement row, int round, JsonElement anchor)
        {
            string id = clip.Text("clipId");
            int time = checked(clip.Number("startUs") + row.Number("offsetUs"));
            var scope = row.Field("hitBoxScope");
            var offsets = anchor.Items("samples").ToArray();
            var shape = scope.Field("shape");
            if (shape.Number("shapeType") == TravelPath)
            {
                var local = Vec(scope.Field("positionOffset"));
                if (scope.Number("bindPoint") != 0 || local.X != 0 || local.Z != 0 ||
                    row.Number("offsetUs") <= 0 || shape.Real("radius") <= 0 || shape.Real("height") <= 0 ||
                    shape.Real("pathTargetRadius") < 0)
                    throw new InvalidDataException($"穿越检测 {id} 的起点、时间或范围无效。");
                PathStarts[id] = clip.Number("startUs");
            }
            if (row.Number("offsetUs") < 0 || time >= clip.Number("endUs") ||
                shape.Number("shapeType") is not (1 or 3 or TravelPath) || scope.Number("hitBoxFollowMode") != 1 ||
                Vec(scope.Field("rotationOffset")) != Vector3.Zero || scope.Number("bindPoint") != 0 && offsets.Length == 0)
                throw new InvalidDataException($"命中片段 {id} 第 {round + 1} 轮时间、检测范围或骨骼取样无效。");
            var offset = Vec(scope.Field("positionOffset")) + BoneAt(offsets, time);
            var direction = Vec(row.Field("customHitDirection"));
            int index = 0, previous = 0;
            foreach (var strike in row.Items("strikes"))
            {
                int delay = strike.Number("offsetUs");
                if (delay < previous) throw new InvalidDataException($"命中片段 {id} 第 {round + 1} 轮的命中时间无效。");
                var sample = new Sample(id, round, index, checked(time + delay), strike.Number("hitEffectId"),
                    scope, offset, row.Number("maxHitTargets"), row.Number("hitDirectionMode"), new(direction.X, direction.Y))
                {
                    StartsRound = index == 0 && delay == 0,
                    SortMode = row.Number("targetSortMode"),
                    AllowRole = row.Flag("allowRole"),
                    AllowEnemy = row.Flag("allowEnemy"),
                    Stop = HitStopSpec.Strike(strike),
                    IsHeavyHit = strike.Flag("isHeavyHit")
                };
                // 首击延迟时先记录接触目标，稍后结算首击，不做第二次空间判定。
                if (index == 0 && delay > 0)
                    list.Add(sample with { Hit = -1, Time = time, StartsRound = true, IsHeavyHit = false });
                list.Add(sample);
                previous = delay;
                index++;
            }
            if (index == 0) throw new InvalidDataException($"命中片段 {id} 缺少命中。");
        }
    }

    // 与 Luban EffectTriggerPolicy 一致。通过防御和概率检查后再登记收益。
    internal const int OncePerAction = 4;
    internal const int OncePerStrike = 5;

    internal static bool Applies(JsonElement effect, int index) =>
        (index == 0 || effect.Number("TriggerPolicy") != 2) && effect.Real("Chance") > 0 &&
        (effect.Real("Chance") >= 1 || Random.Shared.NextDouble() < effect.Real("Chance"));
    // 怪物对玩家的入伤沿用原规则，避免将玩家专属养成和联调倍率套到怪物身上。
    internal static double Damage(double attack, JsonElement entry, double defense) =>
        Math.Max(1, attack * entry.Real("Value") - defense);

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
    bool Apply(long entity, int role, ulong instance, int actionId, PartyHitTimeline.Sample sample,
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

    // 路径两端都来自该动作实例已接受的位置，不使用客户端声明的目标或预计落点。
    internal static bool Crossed(WorldCombatTarget body, Vector2 start, Vector2 end, PartyHitTimeline.Sample sample, bool originalTarget)
    {
        var shape = sample.Scope.Field("shape");
        var path = end - start;
        float length2 = path.LengthSquared();
        if (body.Hp <= 0 ||
            Math.Abs(body.Y - sample.Anchor.Y) > body.HalfHeight + shape.Real("height") * .5) return false;
        var position = new Vector2(body.X, body.Z);
        // 正面落点可能就是起点。只允许片段开始时的目标补判，其他目标仍须穿过。
        double range = shape.Real("pathTargetRadius");
        if (originalTarget && range > 0 && Vector2.DistanceSquared(position, end) <= range * range) return true;
        if (length2 < .0001f) return false;
        var relative = position - start;
        float along = Vector2.Dot(relative, path);
        return along > 0 && along <= length2 &&
            (relative - path * (along / length2)).Length() <= body.Radius + shape.Real("radius");
    }

    internal static bool OverlapsBody(WorldCombatTarget body, float x, float z, float yaw, float initialYaw,
        PartyHitTimeline.Sample sample)
    {
        var shape = sample.Scope.Field("shape");
        var (sin, cos) = Math.SinCos(yaw * Math.PI / 180);
        var o = sample.Anchor;
        double dx = body.X - (x + o.X*cos + o.Z*sin), dz = body.Z - (z - o.X*sin + o.Z*cos);
        if (shape.Number("shapeType") == PartyHitTimeline.TravelPath) return false;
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

    public bool Apply(long entity, int role, ulong instance, int actionId, PartyHitTimeline.Sample sample,
        ulong tick, int offset, PartyActionAuthority authority, Vector2 towardsSource)
    {
        if (_state.Hp <= 0) return false;
        int effectId = sample.EffectId;
        if (!_catalog.HitEffects.TryGetValue(effectId, out var data)) return false;
        float before = _state.Hp;
        PartyDirectDamage.Result result = default;
        foreach (var e in data.Items("effects"))
        {
            if (!PartyHitTimeline.Applies(e, sample.Hit)) continue;
            int type = e.Number("EffectType"), target = e.Number("EffectTarget");
            if (type == 1 && target == 1)
            {
                var targetStats = new PartyDirectDamage.Target(_defense, 0, 0, false);
                result = PartyDirectDamage.Resolve(authority.Stats(role), e, targetStats,
                    authority.VoltageExcess(role, effectId), before, Random.Shared.NextDouble());
                _state.Hp = result.RemainingHp;
            }
            if (type == 2 && target == 2) authority.ApplyHitResource(role, instance, e, sample.Clip, sample.Round, sample.Hit);
        }
        if (before <= _state.Hp) return true;
        Hit?.Invoke(new() { TargetEntityId = _state.EntityId, TargetRevision = ++_state.Revision, RemainingHp = _state.Hp,
            Damage = before - _state.Hp, AttackerEntityId = entity, ActionInstance = instance, ActionId = actionId,
            SourceRoleId = role, DamageElement = result.Element, Critical = result.Critical,
            HitEffectId = effectId, ClipId = sample.Clip, Tick = tick, OffsetUs = (uint)offset });
        return true;
    }
}
