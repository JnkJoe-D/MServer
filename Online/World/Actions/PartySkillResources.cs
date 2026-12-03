using System.Text.Json;

namespace MServer.Online;

/// <summary>队伍共享支援点，各成员独立持有能量和角色配置的属性。技能行沿用正式表的条件和固定费用。</summary>
internal sealed class PartySkillResources
{
    private const int Energy = 110, AssistPoint = 300;
    private sealed class Value(double amount, double min, double max)
    {
        internal double Current = Math.Clamp(amount, min, max);
        internal void Add(double delta) => Current = Math.Clamp(Current + delta, min, max);
    }
    private sealed class Member
    {
        internal readonly Dictionary<int,Value> Values = [];
        internal double Regen;
        internal long LastTick = -1;
    }
    private readonly Dictionary<int,Member> _members = [];
    private readonly IReadOnlyDictionary<int, JsonElement> _skills;

    internal PartySkillResources(PartyActionCatalog catalog, IReadOnlyList<int> members)
    {
        _skills = catalog.Skills;
        var assist = new Value(6, 0, 6);
        foreach (int role in members)
        {
            var data = catalog.Definition(role).Data;
            var energy = data.GetProperty("energyStats");
            var state = new Member { Regen = energy.Real("energy_regen_sec") };
            double hp = data.Field("baseStats").Real("hp_base");
            state.Values[10] = new(hp, 0, hp);
            state.Values[Energy] = new(energy.Real("energy_init"), 0, energy.Real("energy_max"));
            state.Values[AssistPoint] = assist;
            foreach (var row in data.GetProperty("specialStats").Items("custom_attributes"))
                state.Values.Add(row.Number("attr_id"), new(row.Real("init_val"), row.Real("min_val"), row.Real("max_val")));
            _members.Add(role, state);
        }
    }

    internal bool IsAlive(int role) => _members[role].Values[10].Current > 0;

    internal void Tick(int role, long now)
    {
        var member = _members[role];
        if (now <= member.LastTick) return;
        if (member.LastTick >= 0) member.Values[Energy].Add(member.Regen * (now - member.LastTick) / 1000);
        member.LastTick = now;
    }

    internal void Modify(int role, int attribute, double amount)
    {
        if (_members[role].Values.TryGetValue(attribute, out var value)) value.Add(amount);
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
        return skill.GetProperty("cost").EnumerateArray().All(c => Math.Abs(c.Real("amount")) <= .0001 ||
            c.Number("cost_type") == 0 && member.Values.ContainsKey(c.Number("attr_id")));
    }

    internal void Commit(int role, int actionId)
    {
        foreach (var cost in _skills[actionId].GetProperty("cost").EnumerateArray())
            if (Math.Abs(cost.Real("amount")) > .0001) Modify(role, cost.Number("attr_id"), -cost.Real("amount"));
    }
}
