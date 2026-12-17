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
    private readonly JsonElement[] _attacks;
    private readonly Dictionary<(string Clip, int Round), HashSet<(long Entity, int Role)>> _contacts = [];
    private readonly List<PendingStrike> _pendingStrikes = [];
    private sealed record PendingStrike(WorldPartyActor Party, ulong Instance, ulong DueTick, PartyHitTimeline.Sample Hit,
        List<(int Role, Vector2 Direction)> Targets, bool MayParry);
    private readonly Dictionary<string, float> _clipYaw = new(StringComparer.Ordinal);
    private readonly Dictionary<(long Entity, string Clip), WorldPartyActor> _warnings = [];
    private PartyActionCatalog.ActionAsset _action = null!;
    private JsonElement[] _motion = [], _loopMotion = [];
    private WorldCombatTarget _body = null!;
    private ulong _tick, _started, _instance, _respawn;
    // 世界 tick 只用于网络、重生与已发出的结算。怪物动作、攻击冷却和失衡使用独立微秒时钟。
    private long _clockUs, _actionStartUs, _readyUs, _stunUntilUs, _advancedUs;
    private int _scalePermille = 1000;
    private ulong _slowUntil;
    internal ulong StunRound { get; private set; }
    internal float Hp => _body.Hp;
    internal bool CanChain => Alive && _stunUntilUs != 0 && _action.Guid != Stun.Text("end");
    internal long StunRemainingUs => Alive ? Math.Max(0, _stunUntilUs - _clockUs) : 0;
    private long _attackTarget;
    private long _now;
    private float _yaw;
    private readonly PartyDirectDamage.Target[] _targets;
    private EnemyAnomaly _anomaly = null!;
    internal PartyDirectDamage.Trace? LastSettlement { get; private set; }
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

    public WorldEnemy(PartyActionCatalog catalog, Func<long> allocateId, ulong spawnTick = 0)
    {
        _catalog = catalog;
        _config = catalog.Enemy;
        _targets = PartyDirectDamage.ReadTargets(_config);
        _allocateId = allocateId;
        _tick = spawnTick;
        _attacks = _config.Items("attacks").ToArray();
        if (_attacks.Length == 0 || _attacks.Any(a => !_catalog.HasAction(a.Text("action")) || a.Real("range") <= 0))
            throw new InvalidDataException("敌人攻击序列缺少动作或有效射程。");
        Spawn();
    }

    private HitStopClock _hitStops = new();

    internal void AddHitStop(HitStopSpec stop)
    {
        if (!Alive) return;
        _hitStops.Add(stop);
        if (_attacking && _warnings.Count != 0)
            PublishWarnings(_warnings.Values.Distinct().ToArray(), true);
    }

    private void Spawn()
    {
        _hitStops = new();
        LastSettlement = null;
        _anomaly = new EnemyAnomaly();
        var spawn = PartyHitTimeline.Vec(_config.Field("spawn"));
        _body = new WorldCombatTarget
        {
            EntityId = _allocateId(), X = spawn.X, Y = spawn.Y + (float)_config.Real("halfHeight"), Z = spawn.Z,
            Hp = (float)_config.Real("hp"), MaxHp = (float)_config.Real("hp"), Radius = (float)_config.Real("radius"), HalfHeight = (float)_config.Real("halfHeight")
        };
        _daze = 0;
        _yaw = 180;
        _attackIndex = 0;
        _scalePermille = 1000;
        _slowUntil = 0;
        _readyUs = _clockUs;
        _stunUntilUs = 0;
        _instance = 0;
        Play(Root);
    }

    // 可靠边界与不可靠位姿携带相同的时间锚点。观察者看不到窗口候选和队伍归属。
    internal void UpdateChainClock(PartyChainWindow? window, long target)
    {
        if (!Alive || target != EntityId) return;
        _scalePermille = window?.ScalePermille ?? 1000;
        _slowUntil = window?.DeadlineTick ?? 0;
        Changed?.Invoke(State());
    }

    internal WorldPose Pose() => new()
    {
        EntityId = EntityId, X = _body.X, Z = _body.Z, YawDegrees = _yaw,
        PartyInstance = _instance, PartyRole = _config.Number("id"), PartyPhaseUs = _phase,
        EnemyClock = Clock()
    };

    private WorldEnemyClock Clock()
    {
        var snapshot = new WorldEnemyClock
        {
            ObservedTick = _tick, ClockUs = _clockUs, ActionStartUs = _actionStartUs,
            StunEndUs = CanChain ? _stunUntilUs : 0,
            StunDurationUs = DurationUs(Stun.Real("seconds")),
            DazeRatio = (float)(_daze / Math.Max(1, _config.Real("maxDaze"))),
            ScalePermille = _scalePermille, SlowUntilTick = _slowUntil
        };
        _anomaly.Snapshot(snapshot);
        return snapshot;
    }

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
        _actionStartUs = _clockUs;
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

    internal void Step(ulong tick, long now, IReadOnlyList<WorldPartyActor> parties, PartyChainWindow? window = null)
    {
        // 开窗发生在本 tick 命中结算后。截止 tick 先结完最后一个慢放步，再允许恢复。
        bool ownsSlow = window != null && window.EnemyEntity == EntityId &&
            window.StunRound == StunRound && CanChain;
        long stepUs = WorldSettings.StepUs;
        _advancedUs = (long)(tick - _tick) * stepUs;
        if (ownsSlow)
        {
            ulong from = Math.Max(_tick, window!.StartTick);
            ulong to = Math.Min(tick, window.DeadlineTick);
            if (to > from)
                _advancedUs -= (long)(to - from) * stepUs * (1000 - window.ScalePermille) / 1000;
        }
        _advancedUs = _hitStops.Advance((long)(tick - _tick) * stepUs, _advancedUs);
        _tick = tick; _now = now;
        if (Alive)
        {
            bool frozen = _anomaly.Frozen;
            var due = _anomaly.Advance(_advancedUs, StunRemainingUs > 0, out long actionStep);
            _advancedUs = actionStep;
            _clockUs += actionStep;
            PayAnomaly(due, tick, 0);
            if (!Alive) { Die(); return; }
            if (_anomaly.Frozen) return;
            if (frozen) Changed?.Invoke(State());
            ResolvePendingStrikes();
            if (_advancedUs == 0) return;
        }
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
        if (_stunUntilUs != 0)
        {
            long durationUs = DurationUs(Stun.Real("seconds"));
            _daze = durationUs <= 0 ? 0 : _config.Real("maxDaze") * StunRemainingUs / durationUs;
            Advance(null);
            if (_clockUs >= _stunUntilUs && (!ownsSlow || tick >= window!.DeadlineTick) &&
                _action.Guid != Stun.Text("end")) Play(Stun.Text("end"));
            else if (_action.Guid == Stun.Text("end") && _phase == _action.Duration)
            {
                _stunUntilUs = 0; _daze = 0; Play(Root);
            }
            else if (_phase == _action.Duration && _action.Guid != Stun.Text("loop"))
            {
                // 失衡起手和临时受击共用收尾，原截止时间和连携轮次不变。
                Play(Stun.Text("loop"));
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
        if (target != null && _clockUs >= _readyUs && distance <= entry.Real("range"))
        {
            Face(target);
            _attackTarget = target.EntityId;
            Play(entry.Text("action"), true);
            PublishWarnings(parties);
            return;
        }
        string next = Root;
        if (target != null && _clockUs < _readyUs && (_readyUs - _clockUs) <= DurationUs(_config.Real("strafeDuration")) &&
            distance <= _config.Real("strafeRange"))
            next = Walk.Text("strafe");
        else if (target != null && distance > (_clockUs >= _readyUs ? entry.Real("range") : _config.Real("strafeRange")))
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
        _readyUs = _clockUs + DurationUs(_config.Real("attackInterval"));
    }

    private bool IsLocomotion(string guid) => Walk.EnumerateObject().Any(x =>
        x.Value.ValueKind == JsonValueKind.String && x.Value.GetString() == guid);

    private void Advance(WorldPose? face)
    {
        if (face != null) Face(face);
        int previous = _phase;
        int duration = _action.Duration;
        long elapsed = _clockUs - _actionStartUs;
        _phase = _action.Loop ? (int)(elapsed % duration) : (int)Math.Min(elapsed, duration);
        // 部分原始步态靠状态机重复播放，播放完的这一帧先保留终点。
        bool afterFirst = _action.Loop && elapsed >= duration;
        if (afterFirst && _phase < previous)
        {
            // 在交界两侧分别取样，首圈和稳态曲线有各自的终点。
            var outgoing = elapsed - _advancedUs < duration ? _motion : _loopMotion;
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
    private static long DurationUs(double seconds) => (long)Ticks(seconds) * WorldSettings.StepUs;
    private static ulong Ticks(double seconds) => (ulong)Math.Ceiling(Math.Max(0, seconds) * WorldSettings.TickRate);

    private void PublishWarnings(IReadOnlyList<WorldPartyActor> parties, bool retimeOnly = false)
    {
        ulong Due(int phase) => _tick + (ulong)((_hitStops.RealDuration(phase - _phase) +
            WorldSettings.StepUs - 1) / WorldSettings.StepUs);
        foreach (var clip in _action.Data.Items("clips"))
        {
            if (clip.Text("type") != "AttackWarningClip" || clip.Number("startUs") > _phase || clip.Number("endUs") <= _phase) continue;
            string id = clip.Text("clipId");
            var hit = _action.Hits.Samples.FirstOrDefault(s => s.Hit == 0 && s.Time >= clip.Number("startUs"));
            if (hit == null) continue;
            ulong impact = Due(hit.Time);
            ulong expires = Math.Min(impact, Due(clip.Number("endUs")));
            if (_tick >= impact) continue;
            foreach (var party in parties)
            {
                if (party.Active.EntityId != _attackTarget) continue;
                var key = (party.Active.EntityId, id);
                if (retimeOnly)
                {
                    if (_warnings.ContainsKey(key)) party.RetimeThreat(EntityId, _instance, id, impact, expires);
                    continue;
                }
                if (!_warnings.TryAdd(key, party)) continue;
                party.OpenThreat(new WorldPartyThreat
                {
                    SourceEntityId = EntityId, SourceInstance = _instance, ClipId = id,
                    X = _body.X, Z = _body.Z, Yaw = _yaw, ClipDataJson = clip.Field("data").GetRawText(),
                    ImpactTick = impact,
                    ExpiresTick = expires
                }, _tick);
            }
        }
    }

    internal void Forget(WorldPartyActor party)
    {
        _pendingStrikes.RemoveAll(strike => strike.Party == party);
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
            if (!hit.AllowRole) continue;
            if (hit.StartsRound) SelectContacts(parties, hit, contacts);
            if (hit.DetectionOnly || hit.EffectId == 0) continue;
            foreach (var party in parties)
            {
                ulong settle = party.SettlementTick(EntityId, instance, _tick);
                bool mayParry = hit.Hit == 0 && party.Active.EntityId == _attackTarget;
                if (settle <= _tick && mayParry &&
                    party.TryResolveParry(party.ActiveRole, EntityId, instance, _tick, _now))
                {
                    if (_instance != instance) return;
                    continue;
                }
                List<(int Role, Vector2 Direction)>? delayed = settle > _tick ? [] : null;
                foreach (var pose in party.VisiblePoses)
                {
                    var victim = (pose.EntityId, pose.PartyRole);
                    if (!contacts.Contains(victim)) continue;
                    var direction = PartyDefense.TowardsHitSource(_body.X, _body.Z, _yaw, _clipYaw[hit.Clip], pose.X, pose.Z, hit);
                    if (delayed != null) delayed.Add((pose.PartyRole, direction));
                    else
                    {
                        if (party.ReceiveHit(pose.PartyRole, hit.EffectId, hit.Hit,
                            _config.Real("attack"), direction, _tick, _now, EntityId, instance) == PartyHitOutcome.Hit)
                            party.StopOnContact(pose.PartyRole, hit.Stop);
                        if (_instance != instance) return;
                    }
                }
                if (delayed != null)
                    _pendingStrikes.Add(new(party, instance, settle, hit, delayed, mayParry));
            }
        }
    }

    // 全部可见角色共同参与本轮目标排序。后续子击只读接触记录。
    private void SelectContacts(IReadOnlyList<WorldPartyActor> parties, PartyHitTimeline.Sample hit,
        HashSet<(long Entity, int Role)> contacts)
    {
        var ranked = hit.Limit > 0 && hit.SortMode != 0
            ? new List<(double Score, long Entity, int Role)>() : null;
        var (sin, cos) = Math.SinCos(_yaw * Math.PI / 180);
        double x = _body.X + hit.Anchor.X * cos + hit.Anchor.Z * sin;
        double z = _body.Z - hit.Anchor.X * sin + hit.Anchor.Z * cos;
        foreach (var party in parties)
        {
            foreach (var pose in party.VisiblePoses)
            {
                if (!party.CanBeHit(pose.PartyRole) || !PartyCombatTarget.OverlapsBody(
                    new WorldCombatTarget { X = pose.X, Z = pose.Z, Y = .9f, Radius = .35f, HalfHeight = .9f },
                    _body.X, _body.Z, _yaw, _clipYaw[hit.Clip], hit)) continue;
                if (ranked == null)
                {
                    contacts.Add((pose.EntityId, pose.PartyRole));
                    if (hit.Limit > 0 && contacts.Count >= hit.Limit) return;
                }
                else
                {
                    double score = hit.SortMode == 2 ? Random.Shared.NextDouble() : double.Hypot(pose.X - x, pose.Z - z);
                    ranked.Add((score, pose.EntityId, pose.PartyRole));
                }
            }
        }
        if (ranked == null) return;
        ranked.Sort();
        foreach (var candidate in ranked)
        {
            contacts.Add((candidate.Entity, candidate.Role));
            if (contacts.Count >= hit.Limit) break;
        }
    }

    private void ResolvePendingStrikes()
    {
        if (_pendingStrikes.Count == 0) return;
        var ready = _pendingStrikes.Where(s => s.DueTick <= _tick || s.Instance != _instance).ToArray();
        foreach (var strike in ready)
        {
            _pendingStrikes.Remove(strike);
            if (strike.Instance != _instance || !Alive) continue;
            if (strike.MayParry && strike.Party.TryResolveParry(strike.Party.ActiveRole, EntityId, strike.Instance, _tick, _now))
                continue;
            foreach (var target in strike.Targets)
            {
                if (strike.Party.ReceiveHit(target.Role, strike.Hit.EffectId, strike.Hit.Hit,
                    _config.Real("attack"), target.Direction, _tick, _now, EntityId, strike.Instance) == PartyHitOutcome.Hit)
                    strike.Party.StopOnContact(target.Role, strike.Hit.Stop);
                if (_instance != strike.Instance) break;
            }
        }
    }

    public WorldCombatTarget Describe() => _body.Clone();

    public double? Distance(float x, float z, bool locked)
    {
        // 与客户端 TargetLocker 和练习靶一致，避免脱锁半径小于入锁半径时逐次翻转。
        var cfg = _catalog.Data.Field("lockConfig");
        double range = cfg.Real("LockRadius");
        if (locked) range = Math.Max(range, cfg.Real("LoseRadius"));
        double distance = double.Hypot(x - _body.X, z - _body.Z);
        return Alive && distance <= range ? double.Hypot(distance, _body.Y) : null;
    }

    public bool Overlaps(float x, float z, float yaw, float initialYaw, PartyHitTimeline.Sample sample) =>
        Alive && PartyCombatTarget.OverlapsBody(_body, x, z, yaw, initialYaw, sample);

    public bool Apply(long entity, int role, ulong instance, int actionId, PartyHitTimeline.Sample sample,
        ulong tick, int offset, PartyActionAuthority authority, Vector2 towardsSource)
    {
        int effect = sample.EffectId;
        return Receive(effect, sample.Hit, authority.Stats(role),
            entity, instance, actionId, sample.Clip, tick, offset, towardsSource, role, authority, sample.Round, sample.IsHeavyHit);
    }

    internal void Counter(long source, int effect, WorldPartyActor party)
    {
        if (source == EntityId && _action.Hits.Samples.FirstOrDefault() is { } hit)
        {
            var active = party.Active;
            var direction = new Vector2(active.Pose.X - _body.X, active.Pose.Z - _body.Z);
            Receive(effect, 0, party.Stats(party.ActiveRole),
                active.EntityId, active.Instance, _catalog.Action(active.ActionGuid).Data.Number("id"), hit.Clip, _tick, 0, direction, party.ActiveRole);
        }
    }

    private bool Receive(int effect, int index, PartyRoleStats stats, long entity, ulong instance, int actionId, string clip, ulong tick, int offset, Vector2 towardsSource,
        int role, PartyActionAuthority? authority = null, int round = 0, bool heavy = false)
    {
        if (!Alive) return false;
        var defense = PartyDefense.At(_catalog, _config, _action, _phase);
        if (defense.Interception != PartyHitOutcome.Hit) return false;
        float before = _body.Hp;
        double previousDaze = _daze;
        // 整段以命中前状态结算，刚打满失衡的一段不追溯增伤，退出动作也不享受易伤。
        var target = _targets[_catalog.DamageElements.GetValueOrDefault(effect)] with { Stunned = StunRemainingUs > 0 };
        PartyDirectDamage.Result result = default;
        double buildup = 0;
        double excess = authority?.VoltageExcess(role, effect) ?? 0;
        ulong previousInstance = _instance;
        int reaction = 0;
        foreach (var entry in _catalog.HitEffects.GetValueOrDefault(effect).Items("effects"))
        {
            // 整个有效段只判断一次防御。允许纯收益片段和致死段，反击仍只处理受击方。
            if (entry.Number("EffectTarget") == 2)
            {
                if (authority != null && entry.Number("EffectType") == 2 && PartyHitTimeline.Applies(entry, index))
                    authority.ApplyHitResource(role, instance, entry, clip, round, index);
                continue;
            }
            if (entry.Number("EffectTarget") != 1 || !PartyHitTimeline.Applies(entry, index)) continue;
            if (entry.Number("EffectType") == 1)
            {
                result = PartyDirectDamage.Resolve(stats, entry, target, excess, before, Random.Shared.NextDouble(), _anomaly.Frostbite);
                buildup = entry.Real("AnomalyBuildup");
                _body.Hp = result.RemainingHp;
            }
            if (entry.Number("EffectType") == 2 && entry.Number("AttrId") == 310 && _stunUntilUs == 0)
            {
                double delta = PartyDirectDamage.Daze(entry.Real("Value"), stats.Impact, excess, target.DazeResistance, authority == null);
                _daze = Math.Clamp(_daze + delta, 0, _config.Real("maxDaze"));
            }
            if (!defense.SuperArmor && entry.Number("InterruptLevel") > 0 && entry.Number("InterruptLevel") >= defense.Resilience)
                reaction = entry.Number("HitReaction");
        }
        LastSettlement = new PartyDirectDamage.Trace(role, effect, index, stats, target, excess, before, previousDaze, _daze, result);
        bool wasFrozen = _anomaly.Frozen;
        if (_body.Hp < before)
        {
            var source = new EnemyAnomaly.Source(entity, role, instance, actionId, clip, effect);
            var reactionResult = Alive && authority != null
                ? _anomaly.Hit(source, stats, result, buildup, target, heavy) : default;
            Hit?.Invoke(new WorldCombatHit { TargetEntityId = EntityId, TargetRevision = ++_body.Revision, RemainingHp = _body.Hp,
                Damage = before - _body.Hp, AttackerEntityId = entity, ActionInstance = instance, ActionId = actionId,
                SourceRoleId = role, DamageElement = result.Element, Critical = result.Critical,
                AppliedAnomaly = reactionResult.Applied,
                HitEffectId = effect, ClipId = clip, Tick = tick, OffsetUs = (uint)offset });
            PayAnomaly(reactionResult.FollowUp, tick, offset);
            PayAnomaly(reactionResult.Disorder, tick, offset);
        }
        if (!Alive) Die();
        else if (_stunUntilUs == 0 && _daze >= _config.Real("maxDaze"))
        {
            if (_attacking) FinishAttack();
            StunRound++;
            _stunUntilUs = _clockUs + DurationUs(Stun.Real("seconds"));
            Play(Stun.Text("start"));
        }
        else if (_anomaly.Frozen)
        {
            // 终止尚未结算的攻击和预警。失衡中保留既有动作及轮次。
            if (_attacking)
            {
                FinishAttack();
                _pendingStrikes.Clear();
                Play(Root);
            }
        }
        else if (reaction != 0 && (_stunUntilUs == 0 ||
            (StunRemainingUs > 0 && Stun.Flag("allowHitReactions"))))
        {
            string guid = PartyDefense.Reaction(_config, reaction, towardsSource, _yaw, out float yaw);
            if (guid.Length != 0)
            {
                if (_attacking) FinishAttack();
                _yaw = yaw;
                Play(guid);
            }
        }
        // 霸体或无硬直时没有 Play 广播，仍需把本次失衡变化同步给所有观察端。
        if (Alive && _instance == previousInstance && (_daze != previousDaze || wasFrozen != _anomaly.Frozen))
            Changed?.Invoke(State());
        return true;
    }

    // 异常直接结算独立扣血，绝不回到打击片段、收益、失衡或积蓄入口。
    private void PayAnomaly(EnemyAnomaly.Settlement settlement, ulong tick, int offset)
    {
        if (!Alive || settlement.Damage <= 0) return;
        float before = _body.Hp;
        double amount = Math.Max(1, Math.Round(settlement.Damage, MidpointRounding.AwayFromZero));
        _body.Hp = (float)Math.Max(0, before - amount);
        if (_body.Hp >= before) return;
        var owner = settlement.Owner;
        Hit?.Invoke(new WorldCombatHit
        {
            TargetEntityId = EntityId, TargetRevision = ++_body.Revision, RemainingHp = _body.Hp,
            Damage = before - _body.Hp, AttackerEntityId = owner.Entity, SourceRoleId = owner.Role,
            ActionInstance = owner.Instance, ActionId = owner.Action, HitEffectId = owner.Effect, ClipId = owner.Clip,
            DamageElement = settlement.Element, AnomalyKind = settlement.Kind, Tick = tick, OffsetUs = (uint)offset
        });
    }

    private void Die()
    {
        CloseWarnings();
        _pendingStrikes.Clear();
        Removed?.Invoke(EntityId);
        _respawn = _tick + Ticks(_config.Real("respawnSeconds"));
    }
}
