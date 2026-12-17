using System.Numerics;
using System.Text.Json;

namespace MServer.Online;

internal enum PartyHitOutcome { NoHit, Hit, Invincible, PerfectEvade, Parried }

/// <summary>使用角色的受击方向配置和当前片段 Buff。在同一命中时点决定打断与无敌。</summary>
internal readonly record struct PartyDefense(int Resilience, bool SuperArmor, PartyHitOutcome Interception)
{
    private static readonly string[] Slots = ["frontAction","backAction","leftAction","rightAction",
        "frontUpAction","frontDownAction","backUpAction","backDownAction"];

    internal static PartyDefense At(PartyActionCatalog catalog, JsonElement role, PartyActionCatalog.ActionAsset action, int phase)
    {
        var stats = role.Field("specialStats");
        double resilience = stats.Real("baseResilience");
        bool armor = stats.Items("immune_tags").Any(t => t.ValueKind == JsonValueKind.String && t.GetString() == "SuperArmor");
        int priority = -1;
        var outcome = PartyHitOutcome.Hit;
        // 初始条目来自底层角色表。动作片段引用完整配置，按开始顺序处理互斥组。
        var active = stats.Items("initial_buffs").Select(b => b.GetInt32()).ToHashSet();
        var groups = new Dictionary<int, int>();
        foreach (var clip in action.Data.Items("clips")
            .Where(c => c.Text("type") == "BuffClip" && c.Number("startUs") <= phase &&
                c.Field("data").Number("lifetimeMode") == 0)
            .OrderBy(c => c.Number("startUs")))
        {
            int id = clip.Field("data").Number("buffId");
            var config = catalog.BuffConfigs[id];
            if (config.Group > 0) groups[config.Group] = phase < clip.Number("endUs") ? config.Logic : 0;
            else if (phase < clip.Number("endUs")) active.Add(config.Logic);
        }
        foreach (int logic in groups.Values) if (logic > 0) active.Add(logic);
        // 判定片段不能单独延长无敌。兼容旧图单片段，重新发布后按两个区间交集结算。
        bool invincible = active.Any(id => catalog.Buffs[id].Items("effects").Any(e => e.Number("effect_type") == 20));
        foreach (var id in active)
        {
            var buff = catalog.Buffs[id];
            foreach (var effect in buff.Items("effects"))
            {
                int kind = effect.Number("effect_type");
                if (kind == 0 && effect.Number("attr_id") == 290 && effect.Number("param_int1") == 0)
                    resilience += effect.Real("param_float1");
                if (kind is not (10 or 20)) continue;
                if (kind == 10 && !invincible && catalog.SeparateEvadeWindow) continue;
                int order = effect.Number("param_int1");
                if (order <= 0) order = kind == 10 ? 300 : 50;
                if (order <= priority) continue;
                priority = order;
                outcome = kind == 10 ? PartyHitOutcome.PerfectEvade : PartyHitOutcome.Invincible;
            }
        }
        return new((int)Math.Max(0,Math.Round(resilience)), armor, outcome);
    }

    // 方向模式沿用单机 ATHitHandler，使用同一份检测锚点和片段开始朝向。
    internal static Vector2 TowardsHitSource(float x, float z, float yaw, float initialYaw,
        float targetX, float targetZ, PartyHitTimeline.Sample sample)
    {
        var origin = new Vector2(x, z);
        var target = new Vector2(targetX, targetZ);
        var direction = sample.HitDirectionMode switch
        {
            1 => origin + Rotate(new Vector2(sample.Anchor.X, sample.Anchor.Z), yaw) - target,
            2 => -Rotate(sample.CustomHitDirection, initialYaw),
            _ => origin - target
        };
        if (direction.LengthSquared() < .0001f && sample.HitDirectionMode == 1) direction = origin - target;
        return direction.LengthSquared() < .0001f ? -Rotate(Vector2.UnitY, yaw) : direction;
    }

    private static Vector2 Rotate(Vector2 v, float yaw)
    {
        var (sin, cos) = Math.SinCos(yaw * Math.PI / 180);
        return new((float)(v.X * cos + v.Y * sin), (float)(v.Y * cos - v.X * sin));
    }

    internal static string Reaction(JsonElement role, int kind, Vector2 towardsSource, float currentYaw, out float yaw)
    {
        float sourceYaw = towardsSource.LengthSquared() < .0001f ? currentYaw
            : (float)(Math.Atan2(towardsSource.X, towardsSource.Y) * 180 / Math.PI);
        double horizontal = Math.IEEERemainder(sourceYaw - currentYaw, 360);
        yaw = currentYaw;
        var entries = role.Items("hitReactions").ToArray();
        var visited = new HashSet<int>();
        while (kind != 0 && visited.Add(kind))
        {
            var entry = entries.FirstOrDefault(e => e.Number("reactionType") == kind);
            if (Slots.Any(s => entry.Text(s).Length > 0))
            {
                bool back = Math.Abs(horizontal) > 90;
                string? side = horizontal is < -45 and > -135 ? Slots[2] :
                    horizontal is > 45 and < 135 ? Slots[3] : null;
                bool hasSide = side != null && entry.Text(side).Length > 0;
                string action = hasSide ? entry.Text(side!) : back && entry.Text(Slots[1]).Length > 0
                    ? entry.Text(Slots[1]) : entry.Text(Slots[0]).Length > 0 ? entry.Text(Slots[0]) : entry.Text(Slots[1]);
                bool frontFallback = !hasSide && (Math.Abs(horizontal) > 45) &&
                    (!back || entry.Text(Slots[1]).Length == 0) && entry.Text(Slots[0]).Length != 0;
                int policy = entry.Number("turnaroundPolicy");
                if (policy == 1 || (policy == 0 && frontFallback)) yaw = sourceYaw;
                return action;
            }
            int fallback = entry.Number("fallbackType");
            if (fallback != 0 && fallback != kind) { kind = fallback; continue; }
            kind = kind switch { 60 => 50, 50 => 30, 30 => 20, _ => 0 };
            if (!entries.Any(e => e.Number("reactionType") == kind)) break;
        }
        return "";
    }
}
