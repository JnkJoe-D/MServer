using System.Text.Json;

namespace MServer.Online;

/// <summary>队伍共享支援点，各成员独立持有能量和角色配置的属性。按正式表结算固定费用与当前值百分比。</summary>
internal sealed class PartySkillResources
{
    private const int Energy = 110, Decibel = 150, AssistPoint = 300, Voltage = 2020;
    private const int FixedValue = 0, PercentCurrent = 2;
    private sealed class Value(double amount, double min, double max)
    {
        internal double Current = Math.Clamp(amount, min, max);
        internal void Add(double delta) => Current = Math.Clamp(Current + delta, min, max);
    }
    private sealed class Member(PartyRoleStats stats)
    {
        internal PartyRoleStats Stats { get; } = stats;
        internal readonly Dictionary<int,Value> Values = [];
        internal double Regen, VoltageSpent, DecibelRate;
    }
    private readonly Dictionary<int,Member> _members = [];
    private readonly IReadOnlyDictionary<int, JsonElement> _skills;

    internal PartySkillResources(PartyActionCatalog catalog, IReadOnlyList<int> members, IReadOnlyDictionary<int, int> levels)
    {
        _skills = catalog.Skills;
        var assist = new Value(6, 0, 6);
        foreach (int role in members)
        {
            var data = catalog.Definition(role).Data;
            var energy = data.GetProperty("energyStats");
            var stats = PartyRoleStats.AtLevel(data.GetProperty("baseStats"), levels[role]) with
            {
                AnomalyMastery = data.Real("anomalyMastery", 100),
                AnomalyProficiency = data.Real("anomalyProficiency", 100)
            };
            if (stats.AnomalyMastery < 0 || stats.AnomalyProficiency < 0)
                throw new InvalidDataException("异常掌控和精通不能为负数。");
            var state = new Member(stats) { Regen = energy.Real("energy_regen_sec"), DecibelRate = energy.Real("decibel_gen_rate") };
            double hp = stats.MaxHp;
            state.Values[10] = new(hp, 0, hp);
            state.Values[Energy] = new(energy.Real("energy_init"), 0, energy.Real("energy_max"));
            state.Values[Decibel] = new(0, 0, 3000);
            state.Values[AssistPoint] = assist;
            foreach (var row in data.GetProperty("specialStats").Items("custom_attributes"))
                state.Values.Add(row.Number("attr_id"), new(row.Real("init_val"), row.Real("min_val"), row.Real("max_val")));
            _members.Add(role, state);
        }
    }

    internal PartyRoleStats Stats(int role) => _members[role].Stats;
    // 突刺和收招的受击动作不同，但共享起手时的电压快照。
    internal double VoltageExcess(int role, int effect) =>
        effect is 1050080 or 1050081 ? Math.Clamp(_members[role].VoltageSpent - 75, 0, 25) : 0;

    internal bool IsAlive(int role) => _members[role].Values[10].Current > 0;

    // 只由世界固定步驱动。后台成员与前台同速，死亡期间不累计。
    internal void Advance(ulong ticks)
    {
        double seconds = ticks / (double)WorldSettings.TickRate;
        foreach (var member in _members.Values)
            if (member.Values[10].Current > 0)
                member.Values[Energy].Add(member.Regen * seconds);
    }

    internal void Modify(int role, int attribute, double amount)
    {
        if (!_members[role].Values.TryGetValue(attribute, out var value)) return;
        if (attribute == Decibel && amount > 0) amount *= _members[role].DecibelRate;
        value.Add(amount);
        // 与单机逐击获电精度一致，确保刚好达到 75 点时允许强化。
        if (attribute == Voltage) value.Current = Math.Round(value.Current, 3);
    }

    internal IReadOnlyDictionary<int,double> Snapshot(int role) =>
        _members[role].Values.ToDictionary(pair => pair.Key, pair => pair.Value.Current);

    internal bool CanCommit(int role, int actionId)
    {
        if (!_skills.TryGetValue(actionId, out var skill)) return false;
        var member = _members[role];
        foreach (var condition in skill.GetProperty("condition").EnumerateArray())
        {
            if (!member.Values.TryGetValue(condition.Number("attr_id"), out var value)) return false;
            var required = condition.Real("value");
            bool matches = condition.Number("op") switch
            {
                0 => value.Current >= required, 1 => value.Current > required, 2 => value.Current <= required,
                3 => value.Current < required, 4 => Math.Abs(value.Current - required) < 1e-6 * Math.Max(1, Math.Abs(required)),
                _ => false
            };
            if (!matches) return false;
        }
        foreach (var cost in skill.GetProperty("cost").EnumerateArray())
        {
            double amount = cost.Real("amount");
            if (Math.Abs(amount) <= .0001) continue;
            if (!member.Values.ContainsKey(cost.Number("attr_id"))) return false;
            int type = cost.Number("cost_type");
            if (type != FixedValue && (type != PercentCurrent || amount < 0 || amount > 100)) return false;
        }
        return true;
    }

    internal void Commit(int role, int actionId)
    {
        var member = _members[role];
        foreach (var cost in _skills[actionId].GetProperty("cost").EnumerateArray())
        {
            double amount = cost.Real("amount");
            if (Math.Abs(amount) <= .0001) continue;
            int id = cost.Number("attr_id");
            var value = member.Values[id];
            if (cost.Number("cost_type") == PercentCurrent)
            {
                amount = value.Current * (amount / 100);
                if (id == Voltage) member.VoltageSpent = amount;
            }
            value.Add(-amount);
        }
    }
}
