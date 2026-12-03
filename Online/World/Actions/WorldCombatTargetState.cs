using System.Text.Json.Serialization;
using Game.Online.Protocol;

namespace MServer.Online;

internal sealed record WorldStrikeSpec(
    [property: JsonRequired] int ActionId,
    [property: JsonRequired] string ClipId,
    [property: JsonRequired] int SampleUs,
    [property: JsonRequired] int TurnEndUs,
    [property: JsonRequired] double Radius,
    [property: JsonRequired] double Height,
    [property: JsonRequired] double Angle,
    [property: JsonRequired] double OffsetY,
    [property: JsonRequired] int HitEffectId,
    [property: JsonRequired] double DamageMultiplier);

internal sealed record WorldCombatAttackSpec(
    [property: JsonRequired] int ActionId,
    [property: JsonRequired] int TurnEndUs,
    [property: JsonRequired] WorldCombatHitSpec[] Hits);

internal sealed record WorldCombatHitSpec(
    [property: JsonRequired] string ClipId,
    [property: JsonRequired] int SampleUs,
    [property: JsonRequired] double Radius,
    [property: JsonRequired] double Height,
    [property: JsonRequired] double Angle,
    [property: JsonRequired] double OffsetY,
    [property: JsonRequired] int HitEffectId,
    [property: JsonRequired] double DamageMultiplier);

internal sealed record WorldCombatTargetSpec(
    [property: JsonRequired] float X,
    [property: JsonRequired] float Y,
    [property: JsonRequired] float Z,
    [property: JsonRequired] float Radius,
    [property: JsonRequired] float HalfHeight,
    [property: JsonRequired] int Hp,
    [property: JsonRequired] double Defense,
    [property: JsonRequired] double AttackerAttack,
    [property: JsonRequired] double AimRange);

internal readonly record struct WorldStrikeSample(
    WorldActionState Action, WorldActionPose Pose, WorldCombatHitSpec Strike, int SampleIndex, ulong Tick, int OffsetUs);

/// <summary>隔离靶的状态由一个世界持有。以服务器取样位姿做扇形重叠判定。</summary>
internal sealed class WorldCombatTargetState(WorldCombatTargetSpec spec)
{
    public const long EntityId = long.MaxValue;
    private double _hp = spec.Hp;
    private ulong _revision;

    public bool TryAim(WorldActionPose pose, out double x, out double z)
    {
        x = spec.X - pose.X;
        z = spec.Z - pose.Z;
        double square = x * x + z * z;
        return _hp > 0 && square > 0.000001 && square <= spec.AimRange * spec.AimRange;
    }

    public WorldCombatTarget Describe() => new()
    {
        EntityId = EntityId, X = spec.X, Y = spec.Y, Z = spec.Z,
        Radius = spec.Radius, HalfHeight = spec.HalfHeight,
        Hp = (float)_hp, MaxHp = spec.Hp, Revision = _revision
    };

    public WorldCombatHit? TryResolve(long attackerEntityId, WorldStrikeSample sample)
    {
        if (_hp <= 0 || !Overlaps(sample.Pose, sample.Strike)) return null;

        double damage = Math.Min(_hp, Math.Max(1d, spec.AttackerAttack * sample.Strike.DamageMultiplier - spec.Defense));
        _hp -= damage;
        return new WorldCombatHit
        {
            AttackerEntityId = attackerEntityId, ActionInstance = sample.Action.Instance, ActionId = sample.Action.ActionId,
            ClipId = sample.Strike.ClipId, TargetEntityId = EntityId, HitEffectId = sample.Strike.HitEffectId,
            Damage = (float)damage, RemainingHp = (float)_hp, TargetRevision = ++_revision,
            Tick = sample.Tick, OffsetUs = (uint)sample.OffsetUs
        };
    }

    private bool Overlaps(WorldActionPose pose, WorldCombatHitSpec strike)
    {
        if (Math.Abs(spec.Y - strike.OffsetY) > spec.HalfHeight + strike.Height * 0.5) return false;

        double yaw = pose.Yaw * Math.PI / 180;
        double sin = Math.Sin(yaw), cos = Math.Cos(yaw);
        double dx = spec.X - pose.X, dz = spec.Z - pose.Z;
        double x = cos * dx - sin * dz, z = sin * dx + cos * dz;
        double extent = strike.Radius + spec.Radius;
        if (Math.Abs(x) > extent || Math.Abs(z) > extent) return false;

        double distance = Math.Sqrt(x * x + z * z);
        if (distance > extent) return false;
        if (distance <= spec.Radius) return true;

        double bearing = Math.Atan2(Math.Abs(x), z);
        double tolerance = Math.Asin(spec.Radius / distance);
        return bearing - tolerance <= strike.Angle * Math.PI / 360;
    }
}
