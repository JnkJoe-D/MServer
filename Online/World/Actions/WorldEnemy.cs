using System.Numerics;
using System.Text.Json;
using Game.Online.Protocol;

namespace MServer.Online;

/// <summary>世界线程拥有敌人的行为、动作、命中及回收。播放资产由客户端解释。</summary>
internal sealed class WorldEnemy : IPartyCombatTarget
{
    private readonly PartyActionCatalog _catalog;
    private readonly JsonElement _config;
    private readonly Func<long> _allocateId;
    private readonly Func<long, int, WorldPose?> _findAttacker;
    private readonly JsonElement[] _attacks;
    private readonly Dictionary<(string Clip, int Round), HashSet<(long Entity, int Role)>> _contacts = [];
    private readonly Dictionary<string, float> _clipYaw = new(StringComparer.Ordinal);
    private readonly Dictionary<(long Entity, string Clip), WorldPartyActor> _warnings = [];
    private PartyActionCatalog.ActionAsset _action = null!;
    private JsonElement[] _motion = [], _loopMotion = [];
    private WorldCombatTarget _body = null!;
    private ulong _tick, _started, _instance, _ready, _respawn, _stunUntil;
    private long _now;
    private float _yaw;
    private double _daze;
    private int _nextHit, _attackIndex, _phase;
    private bool _attacking;
    private string Root => _config.Text("root");
    private JsonElement Walk => _config.Field("locomotion");
    private JsonElement Stun => _config.Field("stun");
    internal bool Alive => _body.Hp > 0;
    internal long EntityId => _body.EntityId;
    internal event Action<WorldActorInfo>? Spawned;
    internal event Action<long>? Removed;
    internal event Action<WorldPartyActionState>? Changed;
    internal event Action<WorldCombatHit>? Hit;

    public WorldEnemy(PartyActionCatalog catalog, Func<long> allocateId, Func<long, int, WorldPose?> findAttacker)
    {
        _catalog = catalog;
        _config = catalog.Enemy;
        _allocateId = allocateId;
        _findAttacker = findAttacker;
        _attacks = _config.Items("attacks").ToArray();
        if (_attacks.Length == 0 || _attacks.Any(a => !_catalog.HasAction(a.Text("action")) || a.Real("range") <= 0))
            throw new InvalidDataException("敌人攻击序列缺少动作或有效射程。");
        Spawn();
    }

    private void Spawn()
    {
        var spawn = PartyHitTimeline.Vec(_config.Field("spawn"));
        _body = new WorldCombatTarget
        {
            EntityId = _allocateId(), X = spawn.X, Y = spawn.Y + (float)_config.Real("halfHeight"), Z = spawn.Z,
            Hp = (float)_config.Real("hp"), MaxHp = (float)_config.Real("hp"), Radius = (float)_config.Real("radius"), HalfHeight = (float)_config.Real("halfHeight")
        };
        _daze = 0;
        _yaw = 180;
        _attackIndex = 0;
        _ready = _tick;
        _stunUntil = 0;
        _instance = 0;
        Play(Root);
    }

    internal WorldPose Pose() => new()
    {
        EntityId = EntityId, X = _body.X, Z = _body.Z, YawDegrees = _yaw,
        PartyInstance = _instance, PartyRole = _config.Number("id"), PartyPhaseUs = _phase
    };

    private WorldPartyActionState State()
    {
        var state = new WorldPartyActionState
        {
            EntityId = EntityId, Role = _config.Number("id"), ActionGuid = _action.Guid,
            ActiveRole = _config.Number("id"), Instance = _instance, Tick = _started, Pose = Pose(), Visible = Alive
        };
        state.Resources.Add(10, _body.Hp);
        state.Resources.Add(310, _daze);
        return state;
    }

    internal WorldActorInfo DescribeActor()
    {
        var info = new WorldActorInfo { CharacterDefinitionId = _config.Number("id"), Pose = Pose(), PartyAction = State() };
        info.PartyMembers.Add(info.PartyAction);
        return info;
    }

    private void Play(string guid, bool attack = false)
    {
        CloseWarnings();
        _action = _catalog.Action(guid);
        _motion = _action.Data.Items("rawMotion").ToArray();
        _loopMotion = _action.Data.Items("loopMotion").ToArray();
        if (_loopMotion.Length == 0) _loopMotion = _motion;
        _instance++;
        _started = _tick;
        _phase = _nextHit = 0;
        _contacts.Clear();
        _clipYaw.Clear();
        _attacking = attack;
        if (_instance != 1) Changed?.Invoke(State());
    }

    private void CloseWarnings()
    {
        foreach (var (key, party) in _warnings) party.CloseThreat(EntityId, _instance, key.Clip);
        _warnings.Clear();
    }

    internal void Step(ulong tick, long now, IReadOnlyList<WorldPartyActor> parties)
    {
        _tick = tick; _now = now;
        if (!Alive)
        {
            if (tick < _respawn || parties.Count == 0) return;
            Spawn();
            Spawned?.Invoke(DescribeActor());
        }
        var target = parties.Select(p => p.TargetablePose(tick)).OfType<WorldPose>()
            .Where(p => Range(p) <= _config.Field("sensor").Real("DetectionRadius"))
            .MinBy(Range);
        if (_attacking)
        {
            Advance(null);
            PublishWarnings(parties);
            Strike(parties);
            if (_attacking && _phase == _action.Duration)
            {
                FinishAttack();
                Play(Root);
            }
            return;
        }
        if (_stunUntil != 0)
        {
            var durationTicks = Ticks(Stun.Real("seconds"));
            _daze = tick >= _stunUntil || durationTicks == 0 ? 0 :
                _config.Real("maxDaze") * (_stunUntil - tick) / durationTicks;
            Advance(null);
            if (_action.Guid == Stun.Text("start") && _phase == _action.Duration)
                Play(Stun.Text("loop"));
            if (tick >= _stunUntil && _action.Guid != Stun.Text("end")) Play(Stun.Text("end"));
            else if (_action.Guid == Stun.Text("end") && _phase == _action.Duration)
            {
                _stunUntil = 0; _daze = 0; Play(Root);
            }
            return;
        }
        if (_action.Guid == Walk.Text("runEnd") || (_action.Guid != Root && !IsLocomotion(_action.Guid)))
        {
            Advance(null);
            if (_phase == _action.Duration) Play(Root);
            return;
        }
        var entry = _attacks[_attackIndex];
        double distance = target == null ? double.PositiveInfinity : Range(target);
        if (target != null && tick >= _ready && distance <= entry.Real("range"))
        {
            Face(target);
            Play(entry.Text("action"), true);
            PublishWarnings(parties);
            return;
        }
        string next = Root;
        if (target != null && tick < _ready && (_ready - tick) <= Ticks(_config.Real("strafeDuration")) &&
            distance <= _config.Real("strafeRange"))
            next = Walk.Text("strafe");
        else if (target != null && distance > (tick >= _ready ? entry.Real("range") : _config.Real("strafeRange")))
            next = distance - entry.Real("range") > Walk.Real("runThreshold")
                ? (_action.Guid == Walk.Text("runLoop") || _phase == _action.Duration ? Walk.Text("runLoop") : Walk.Text("runStart"))
                : Walk.Text("walk");
        if (_action.Guid == Walk.Text("runLoop") && next == Root) next = Walk.Text("runEnd");
        if (next != _action.Guid) Play(next);
        Advance(target);
    }

    private void FinishAttack()
    {
        _attackIndex = (_attackIndex + 1) % _attacks.Length;
        _ready = _tick + Ticks(_config.Real("attackInterval"));
    }

    private bool IsLocomotion(string guid) => Walk.EnumerateObject().Any(x =>
        x.Value.ValueKind == JsonValueKind.String && x.Value.GetString() == guid);

    private void Advance(WorldPose? face)
    {
        if (face != null) Face(face);
        int previous = _phase;
        int duration = _action.Duration;
        long elapsed = (long)(_tick - _started) * WorldSettings.StepUs;
        _phase = _action.Loop ? (int)(elapsed % duration) : (int)Math.Min(elapsed, duration);
        // 部分原始步态靠状态机重复播放，播放完的这一帧先保留终点。
        bool afterFirst = _action.Loop && elapsed >= duration;
        if (afterFirst && _phase < previous)
        {
            // 在交界两侧分别取样，首圈和稳态曲线有各自的终点。
            var outgoing = elapsed - WorldSettings.StepUs < duration ? _motion : _loopMotion;
            Move(At(outgoing,duration) - At(outgoing,previous), previous);
            previous = 0;
        }
        var curve = afterFirst ? _loopMotion : _motion;
        Move(At(curve,_phase) - At(curve,previous), previous);
        if (_phase == duration && (_action.Guid == Walk.Text("walk") || _action.Guid == Walk.Text("strafe")))
            Play(_action.Guid);
    }

    private void Move(Vector2 movement, int phase)
    {
        var filter = _action.Data.Items("clips").LastOrDefault(c => c.Text("type") == "MotionFilterClip" &&
            c.Number("startUs") <= phase && phase < c.Number("endUs"));
        int mask = filter.Field("data").Number("localDeltaFilterMode");
        if (mask is 1 or 3) movement.X = 0;
        if (mask is 2 or 3) movement.Y = 0;
        var (sin, cos) = Math.SinCos(_yaw * Math.PI / 180);
        var bounds = _catalog.Bounds;
        _body.X = Math.Clamp(_body.X + (float)(movement.X * cos + movement.Y * sin), bounds.MinX + _body.Radius, bounds.MaxX - _body.Radius);
        _body.Z = Math.Clamp(_body.Z + (float)(movement.Y * cos - movement.X * sin), bounds.MinZ + _body.Radius, bounds.MaxZ - _body.Radius);
    }

    private static Vector2 At(JsonElement[] motion, int time)
    {
        int lo = 0, hi = motion.Length - 1;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) / 2;
            if (motion[mid].Number("timeUs") <= time) lo = mid;
            else hi = mid;
        }
        int from = motion[lo].Number("timeUs"), to = motion[hi].Number("timeUs");
        var a = new Vector2(motion[lo].Number("xMicrounits"), motion[lo].Number("zMicrounits"));
        var b = new Vector2(motion[hi].Number("xMicrounits"), motion[hi].Number("zMicrounits"));
        return Vector2.Lerp(a, b, Math.Clamp((time - from) / (float)(to - from), 0, 1)) / 1e6f;
    }

    private double Range(WorldPose p) => double.Hypot(p.X - _body.X, p.Z - _body.Z);
    private void Face(WorldPose p) => _yaw = MathF.Atan2(p.X - _body.X, p.Z - _body.Z) * 180 / MathF.PI;
    private static ulong Ticks(double seconds) => (ulong)Math.Ceiling(Math.Max(0, seconds) * WorldSettings.TickRate);

    private void PublishWarnings(IReadOnlyList<WorldPartyActor> parties)
    {
        foreach (var clip in _action.Data.Items("clips"))
        {
            if (clip.Text("type") != "AttackWarningClip" || clip.Number("startUs") > _phase || clip.Number("endUs") <= _phase) continue;
            string id = clip.Text("clipId");
            var hit = _action.Hits.Samples.FirstOrDefault(s => s.Time >= clip.Number("startUs"));
            foreach (var party in parties)
            {
                var key = (party.Active.EntityId, id);
                if (!_warnings.TryAdd(key, party)) continue;
                party.OpenThreat(new WorldPartyThreat
                {
                    SourceEntityId = EntityId, SourceInstance = _instance, ClipId = id,
                    X = _body.X, Z = _body.Z, Yaw = _yaw, ClipDataJson = clip.Field("data").GetRawText(),
                    ImpactTick = _started + Ticks((hit?.Time ?? clip.Number("endUs")) / 1e6),
                    ExpiresTick = _started + Ticks(_action.Duration / 1e6)
                });
            }
        }
    }

    internal void Forget(WorldPartyActor party)
    {
        foreach (var key in _warnings.Where(x => x.Value == party).Select(x => x.Key).ToArray()) _warnings.Remove(key);
    }

    private void Strike(IReadOnlyList<WorldPartyActor> parties)
    {
        ulong instance = _instance;
        while (instance == _instance && _nextHit < _action.Hits.Samples.Count && _action.Hits.Samples[_nextHit].Time <= _phase)
        {
            var hit = _action.Hits.Samples[_nextHit++];
            _clipYaw.TryAdd(hit.Clip, _yaw);
            var key = (hit.Clip, hit.Round);
            if (!_contacts.TryGetValue(key, out var contacts)) _contacts.Add(key, contacts = []);
            foreach (var party in parties)
            {
                foreach (var pose in party.VisiblePoses)
                {
                    var victim = (pose.EntityId, pose.PartyRole);
                    if (hit.Hit == 0)
                    {
                        if (!party.IsAlive(pose.PartyRole) || hit.Limit > 0 && contacts.Count >= hit.Limit ||
                            !PartyCombatTarget.OverlapsBody(new WorldCombatTarget { X = pose.X, Z = pose.Z, Y = .9f, Radius = .35f, HalfHeight = .9f },
                                _body.X, _body.Z, _yaw, _clipYaw[hit.Clip], hit)) continue;
                        contacts.Add(victim);
                    }
                    else if (!contacts.Contains(victim)) continue;
                    party.ReceiveHit(pose.PartyRole, hit.Detect.Number("hitEffectId"), hit.Hit,
                        _config.Real("attack"), _body.X, _body.Z, 0, _tick, _now, EntityId, instance);
                    if (_instance != instance) return;
                }
            }
        }
    }

    public WorldCombatTarget Describe() => _body.Clone();

    public double? Distance(float x, float z, bool locked)
    {
        double range = _catalog.Data.Field("lockConfig").Real(locked ? "LoseRadius" : "LockRadius");
        double distance = double.Hypot(x - _body.X, z - _body.Z);
        return Alive && distance <= range ? double.Hypot(distance, _body.Y) : null;
    }

    public bool Overlaps(float x, float z, float yaw, float initialYaw, PartyHitTimeline.Sample sample) =>
        Alive && PartyCombatTarget.OverlapsBody(_body, x, z, yaw, initialYaw, sample);

    public void Apply(long entity, int role, ulong instance, int actionId, PartyHitTimeline.Sample sample,
        ulong tick, int offset, PartyActionAuthority authority)
    {
        int effect = sample.Detect.Number("hitEffectId");
        foreach (var entry in _catalog.HitEffects.GetValueOrDefault(effect).Items("effects"))
            if (entry.Number("EffectTarget") == 2 && entry.Number("EffectType") == 2 && PartyHitTimeline.Applies(entry, sample.Hit))
                authority.ModifyResource(role, entry.Number("AttrId"), entry.Real("Value"));
        Receive(effect, sample.Hit, _catalog.Definition(role).Data.Field("baseStats").Real("atk_base"),
            entity, instance, actionId, sample.Clip, tick, offset);
    }

    internal void Counter(long source, int effect, WorldPartyActor party)
    {
        if (source == EntityId && _action.Hits.Samples.FirstOrDefault() is { } hit)
            Receive(effect, 0, _catalog.Definition(party.ActiveRole).Data.Field("baseStats").Real("atk_base"),
            party.Active.EntityId, party.Active.Instance, _catalog.Action(party.Active.ActionGuid).Data.Number("id"), hit.Clip, _tick, 0);
    }

    private void Receive(int effect, int index, double attack, long entity, ulong instance, int actionId, string clip, ulong tick, int offset)
    {
        if (!Alive) return;
        var defense = PartyDefense.At(_catalog, _config, _action, _phase);
        if (defense.Interception != PartyHitOutcome.Hit) return;
        float before = _body.Hp;
        int reaction = 0;
        foreach (var entry in _catalog.HitEffects.GetValueOrDefault(effect).Items("effects"))
        {
            if (entry.Number("EffectTarget") != 1 || !PartyHitTimeline.Applies(entry, index)) continue;
            if (entry.Number("EffectType") == 1)
                _body.Hp = Math.Max(0, _body.Hp - (float)PartyHitTimeline.Damage(attack, entry, _config.Real("defense")));
            if (entry.Number("EffectType") == 2 && entry.Number("AttrId") == 310 && _stunUntil == 0)
                _daze = Math.Clamp(_daze + entry.Real("Value"), 0, _config.Real("maxDaze"));
            if (!defense.SuperArmor && entry.Number("InterruptLevel") > 0 && entry.Number("InterruptLevel") >= defense.Resilience)
                reaction = entry.Number("HitReaction");
        }
        if (_body.Hp < before)
            Hit?.Invoke(new WorldCombatHit { TargetEntityId = EntityId, TargetRevision = ++_body.Revision, RemainingHp = _body.Hp,
                Damage = before - _body.Hp, AttackerEntityId = entity, ActionInstance = instance, ActionId = actionId,
                HitEffectId = effect, ClipId = clip, Tick = tick, OffsetUs = (uint)offset });
        if (!Alive)
        {
            CloseWarnings();
            Removed?.Invoke(EntityId);
            _respawn = tick + Ticks(_config.Real("respawnSeconds"));
        }
        else if (_stunUntil == 0 && _daze >= _config.Real("maxDaze"))
        {
            if (_attacking) FinishAttack();
            _stunUntil = tick + Ticks(Stun.Real("seconds"));
            Play(Stun.Text("start"));
        }
        else if (_stunUntil == 0 && reaction != 0)
        {
            var source = _findAttacker(entity, 0);
            double horizontal = source == null ? 0 : Math.IEEERemainder(
                Math.Atan2(source.X - _body.X, source.Z - _body.Z) * 180 / Math.PI - _yaw, 360);
            string guid = PartyDefense.Reaction(_config, reaction, horizontal, 0);
            if (guid.Length != 0)
            {
                if (_attacking) FinishAttack();
                Play(guid);
            }
        }
    }
}
