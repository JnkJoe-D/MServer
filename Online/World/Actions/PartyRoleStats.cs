using System.Text.Json;

namespace MServer.Online;

/// <summary>由角色存档等级和动作图内的 Luban 配置得到的基础属性。</summary>
internal readonly record struct PartyRoleStats(float MaxHp, float Attack, float Defense, float Impact)
{
    internal int Level { get; init; }
    internal double CritRate { get; init; }
    internal double CritDamage { get; init; }
    internal double PenRate { get; init; }
    internal double PenValue { get; init; }
    internal double StunMultiplier { get; init; }
    internal double AnomalyMastery { get; init; }
    internal double AnomalyProficiency { get; init; }

    internal static PartyRoleStats AtLevel(JsonElement stats, int level)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(level, 1);
        float levelsGained = level - 1;
        return new PartyRoleStats(
            Scale("hp_base", "hp_growth"),
            Scale("atk_base", "atk_growth"),
            Scale("def_base", "def_growth"),
            Scale("impact_base", "impact_growth"))
        {
            Level = level,
            CritRate = stats.Real("crit_rate_base"),
            CritDamage = stats.Real("crit_dmg_base"),
            PenRate = stats.Real("pen_rate_base"),
            PenValue = stats.Real("pen_val_base"),
            StunMultiplier = stats.Real("stun_dmg_mult", 1)
        };

        float Scale(string initial, string growth) =>
            stats.GetProperty(initial).GetSingle() + stats.GetProperty(growth).GetSingle() * levelsGained;
    }
}
