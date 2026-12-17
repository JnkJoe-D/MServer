using Game.Online.Protocol;

namespace MServer.Online;

/// <summary>每个怪物独立持有。按怪物缩放后的时间推进，冻结只停止行动，不阻塞异常本身到期。</summary>
internal sealed class EnemyAnomaly
{
    private const int Ice = 3, Electric = 4;
    private const long Second = 1_000_000, Duration = 10 * Second;
    internal readonly record struct Source(long Entity, int Role, ulong Instance, int Action, string Clip, int Effect);
    internal readonly record struct Settlement(Source Owner, int Element, AnomalyDamageKind Kind, double Damage);
    internal readonly record struct Reaction(bool Applied, Settlement FollowUp, Settlement Disorder);

    // 每段按实际填入量加权。用两个加权和保留每位贡献者各自的攻防和失衡倍率，不持有玩家对象。
    private sealed class Slot
    {
        internal double Amount, Normal, Stunned;
        internal long Ready;
        internal Source Last;

        internal void Add(double points, double power, double stun, Source source)
        {
            double used = Math.Min(100 - Amount, points);
            if (used <= 0) return;
            Amount += used;
            Normal += used * power / 100;
            Stunned += used * power * stun / 100;
            Last = source;
        }
    }

    private readonly Slot _ice = new(), _electric = new();
    private long _now, _end, _thaw, _nextShock;
    private int _active, _lastElement;
    private Source _owner;
    private double _normal, _stunned;
    internal bool Frozen => _thaw > _now;
    internal bool Frostbite => _active == Ice;

    internal void Snapshot(WorldEnemyClock clock)
    {
        clock.IceBuildup = (float)(_ice.Amount / 100);
        clock.ElectricBuildup = (float)(_electric.Amount / 100);
        clock.ActiveAnomaly = _active;
        clock.AnomalyRemainingRatio = _active == 0 ? 0 : (float)(_end - _now) / Duration;
        clock.Frozen = Frozen;
        clock.LastDamageElement = _lastElement;
    }

    private Settlement Pay(AnomalyDamageKind kind, double multiplier, bool stunned) =>
        new(_owner, _active, kind, multiplier * (stunned ? _stunned : _normal));

    internal Settlement Advance(long elapsed, bool stunned, out long actionStep)
    {
        long frozen = Math.Clamp(_thaw - _now, 0L, elapsed);
        actionStep = elapsed - frozen;
        _now += elapsed;
        Settlement shatter = default;
        if (_thaw > 0 && _now >= _thaw)
        {
            shatter = Pay(AnomalyDamageKind.Shatter, 5, stunned);
            _thaw = 0;
        }
        if (_now >= _end) _active = 0;
        return shatter;
    }

    internal Reaction Hit(Source source, PartyRoleStats stats, PartyDirectDamage.Result damage,
        double buildup, PartyDirectDamage.Target target, bool heavy)
    {
        _lastElement = damage.Element;
        var slot = damage.Element switch { Ice => _ice, Electric => _electric, _ => null };
        bool applied = false;
        if (slot != null && buildup > 0 && stats.AnomalyMastery > 0 && target.BuildupResistance < 1)
        {
            double points = buildup * stats.AnomalyMastery / 100 * (1 - target.BuildupResistance);
            double power = stats.Attack * stats.AnomalyProficiency / 100 * (1 + Math.Clamp(stats.Level - 1, 0, 59) / 59d)
                * damage.Bonus * damage.DefenseFactor * damage.ResistanceFactor;
            slot.Add(points, power, stats.StunMultiplier, source);
            applied = slot.Amount >= 100 && _now >= slot.Ready;
        }

        // 先处理旧异常。换掉感电的命中只结算紊乱，不额外多跳一次感电。
        Settlement follow = default, disorder = default;
        bool cross = applied && _active != 0 && _active != damage.Element;
        if (Frozen && (heavy || cross))
        {
            follow = Pay(AnomalyDamageKind.Shatter, 5, target.Stunned);
            _thaw = 0;
        }
        else if (!cross && _active == Electric && _now >= _nextShock)
        {
            follow = Pay(AnomalyDamageKind.Shock, 1.25, target.Stunned);
            _nextShock = _now + Second;
        }
        if (!applied || slot == null) return new(false, follow, default);
        if (cross)
        {
            long seconds = (_end - _now) / Second;
            disorder = Pay(AnomalyDamageKind.Disorder, 4.5 + seconds * (_active == Ice ? .075 : 1.25), target.Stunned);
        }
        _active = damage.Element;
        _end = _now + Duration;
        _thaw = _active == Ice ? _now + 4 * Second : 0;
        if (_active == Electric) _nextShock = Math.Max(_now, _nextShock);
        _normal = slot.Normal;
        _stunned = slot.Stunned;
        _owner = slot.Last;
        slot.Amount = slot.Normal = slot.Stunned = 0;
        slot.Ready = _now + 3 * Second;
        return new(true, follow, disorder);
    }
}
