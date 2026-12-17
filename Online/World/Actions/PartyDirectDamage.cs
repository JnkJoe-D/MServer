using System.Text.Json;

namespace MServer.Online;

/// <summary>玩家直伤只在世界线程结算。记录实际抽样值，复算不依赖下一次随机数。</summary>
internal static class PartyDirectDamage
{
    // 等级系数取自社区伤害公式表，超出已确认等级时使用最近的端点。
    private static readonly int[] DefenseLevels =
    [
        50,54,58,62,66,71,76,82,88,94,100,107,114,121,129,137,145,153,162,172,
        181,191,201,211,222,233,245,256,268,281,293,306,319,333,347,361,375,390,405,421,
        436,452,469,485,502,519,537,555,573,592,610,629,649,669,689,709,730,751,772,794
    ];

    internal readonly record struct Target(double Defense, double Resistance, double DazeResistance, bool Stunned, double BuildupResistance = 0);
    internal readonly record struct Result(int Element, double Roll, bool Critical, double BaseDamage, double Bonus,
        double CriticalFactor, double EffectiveDefense, double DefenseFactor, double ResistanceFactor,
        double StunFactor, double Theory, float RemainingHp);
    internal readonly record struct Trace(int Role, int Effect, int Hit, PartyRoleStats Stats, Target Target,
        double Excess, float HpBefore, double DazeBefore, double DazeAfter, Result Damage);

    // 每个属性独立配置，未列出的属性按零抗性计算。
    internal static Target[] ReadTargets(JsonElement config)
    {
        double defense = config.Real("defense");
        var targets = Enumerable.Repeat(new Target(defense, 0, 0, false), 6).ToArray();
        var seen = new HashSet<int>();
        foreach (var row in config.Items("resistances"))
        {
            int element = row.Number("Element");
            double damage = row.Real("Damage"), daze = row.Real("Daze");
            double buildup = row.Real("Buildup");
            if (buildup is < -1 or > 1 || element is < 1 or > 5 || !seen.Add(element) || damage is < -1 or > 1 || daze is < -1 or > 1)
                throw new InvalidDataException("怪物属性抗性重复或越界。");
            targets[element] = new Target(defense, damage, daze, false, buildup);
        }
        return targets;
    }

    internal static Result Resolve(PartyRoleStats stats, JsonElement entry, Target target,
        double excess, float hp, double roll, bool frostbite = false)
    {
        double basis = Math.Max(0, stats.Attack * entry.Real("Value"));
        double bonus = Math.Max(0, 1 + entry.Real("DamageBonus")) * (1 + Math.Clamp(excess, 0, 25) * .01);
        bool critical = entry.Flag("CanCrit") && roll < Math.Clamp(stats.CritRate, 0, 1);
        double crit = critical ? 1 + Math.Max(0, stats.CritDamage) + (frostbite ? .1 : 0) : 1;
        double defense = Math.Max(0, target.Defense * (1 - Math.Clamp(stats.PenRate, 0, 1)) - Math.Max(0, stats.PenValue));
        double level = DefenseLevels[Math.Clamp(stats.Level, 1, DefenseLevels.Length) - 1];
        double mitigation = level / (level + defense);
        double resistance = Math.Clamp(1 - target.Resistance, 0, 2);
        double stun = target.Stunned ? Math.Max(0, stats.StunMultiplier) : 1;
        double theory = basis * bonus * crit * mitigation * resistance * stun;
        // 零倍率或免疫不能被最低伤害穿透。仅在最后一步取整，实际扣血不能超过剩余生命。
        double damage = theory > 0 ? Math.Max(1, Math.Round(theory, MidpointRounding.AwayFromZero)) : 0;
        return new Result(entry.Number("DamageElement"), roll, critical, basis, bonus, crit, defense,
            mitigation, resistance, stun, theory, (float)Math.Max(0, hp - damage));
    }

    internal static double Daze(double value, double impact, double excess, double resistance, bool counter)
    {
        // 已有配置按冲击力 110 的绝对点数制作。招架固定给点，不套用冲击、属性和联调倍率。
        if (value <= 0 || counter) return value;
        return value * (Math.Max(0, impact) / 110) * (1 + Math.Clamp(excess, 0, 25) * .005)
            * Math.Clamp(1 - resistance, 0, 2) * 3;
    }
}
