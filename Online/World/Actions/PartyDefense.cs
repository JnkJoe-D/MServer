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
        var active = stats.Items("initial_buffs").Select(b => b.GetInt32()).Concat(action.Data.Items("clips")
            .Where(c => c.Text("type") == "BuffClip" && c.Number("startUs") <= phase && phase < c.Number("endUs") &&
                c.Field("data").Number("lifetimeMode") == 0).Select(c => c.Field("data").Number("buffId")));
        foreach (var id in active.Distinct())
        {
            var buff = catalog.Buffs[id];
            foreach (var effect in buff.Items("effects"))
            {
                int kind = effect.Number("effect_type");
                if (kind == 0 && effect.Number("attr_id") == 290 && effect.Number("param_int1") == 0)
                    resilience += effect.Real("param_float1");
                if (kind is not (10 or 20)) continue;
                int order = effect.Number("param_int1");
                if (order <= 0) order = kind == 10 ? 300 : 50;
                if (order <= priority) continue;
                priority = order;
                outcome = kind == 10 ? PartyHitOutcome.PerfectEvade : PartyHitOutcome.Invincible;
            }
        }
        return new((int)Math.Max(0,Math.Round(resilience)), armor, outcome);
    }

    internal static string Reaction(JsonElement role, int kind, double horizontal, double vertical)
    {
        var entries = role.Items("hitReactions").ToArray();
        var visited = new HashSet<int>();
        while (kind != 0 && visited.Add(kind))
        {
            var entry = entries.FirstOrDefault(e => e.Number("reactionType") == kind);
            if (Slots.Any(s => entry.Text(s).Length > 0))
            {
                bool back = Math.Abs(horizontal) > 90;
                string? slot = vertical > 25 ? Slots[back ? 6 : 4] : vertical < -25 ? Slots[back ? 7 : 5] : null;
                if (slot != null && entry.Text(slot).Length > 0) return entry.Text(slot);
                slot = horizontal is < -45 and > -135 ? Slots[2] : horizontal is > 45 and < 135 ? Slots[3] : null;
                if (slot != null && entry.Text(slot).Length > 0) return entry.Text(slot);
                if (back && entry.Text(Slots[1]).Length > 0) return entry.Text(Slots[1]);
                return entry.Text(Slots[0]).Length > 0 ? entry.Text(Slots[0]) : entry.Text(Slots[1]);
            }
            int fallback = entry.Number("fallbackType");
            if (fallback != 0 && fallback != kind) { kind = fallback; continue; }
            kind = kind switch { 60 => 50, 50 => 30, 30 => 20, _ => 0 };
            if (!entries.Any(e => e.Number("reactionType") == kind)) break;
        }
        return "";
    }
}
