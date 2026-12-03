using Game.Online.Protocol;

namespace MServer.Online;

/// <summary>连接拥有的队伍。每名队员独立记录播放实例、时间与根位置。</summary>
internal sealed class WorldPartyActor
{
    private sealed class Member
    {
        public required int Role;
        public required string Guid;
        public ulong Instance = 1;
        public ulong StartedTick;
        public int EntryUs, SkippedUs, CurrentPhase;
        public float X, Z, Yaw;
        public bool Visible;
        public uint LastPose, LastSeenPose;
        public readonly Queue<PoseRecord> PoseHistory = new(PoseHistoryLimit);
        public ulong LastPoseTick;
        public double TravelCredit;
        public WorldPartyPlacement Placement = new();
        public bool TargetLocked;
        public int NextHit;
        public readonly Dictionary<string,float> ClipYaw = [];
        public readonly HashSet<(string Clip, int Round)> HitRounds = [];
    }

    private readonly record struct PoseRecord(ulong Tick, uint Sequence, uint Generation, float X, float Z, float Yaw);
    private const int PoseHistoryLimit = 8;
    private const int SendToleranceUs = 250_000;
    private const double PoseBurstSeconds = .35;
    private readonly double _maxSpeed;
    private readonly long _entity;
    private readonly PartyActionCatalog _catalog;
    private readonly PartyActionAuthority _authority;
    private readonly IPartyCombatTarget? _target;
    private readonly PartyThreats _threats = new();
    private ulong _currentTick;
    private PartySwitchDefense? _parry;
    private int _parryingRole;
    internal event Action<long, int>? Parried;
    public event Action<WorldPartyActionState>? ResourcesChanged;
    internal Action<string>? PoseTrace;
    private readonly Dictionary<int, Member> _members = new();
    private uint _lastIntent, _lastInput;
    private long? _clockOffsetUs;
    // 输入在 Unity 的真实时间域记录。保留同一可靠批次中各个按键的间隔，
    // 同时用服务器收包时刻限制客户端时钟能够影响裁决的范围。
    private long OnInputClock(long clientUs, long arrivalMs)
    {
        if (clientUs <= 0 || clientUs > long.MaxValue / 4) return arrivalMs;
        _clockOffsetUs ??= arrivalMs * 1000 - clientUs;
        return Math.Clamp((clientUs + _clockOffsetUs.Value) / 1000, arrivalMs - SendToleranceUs / 1000, arrivalMs + SendToleranceUs / 1000);
    }

    public WorldPartyActor(long entity, int initialRole, IReadOnlyList<int> owned, PartyActionCatalog catalog,
        ulong tick, float spawnX, IPartyCombatTarget? target = null,
        double maxSpeed = WorldSettings.PlayerMaxSpeed)
    {
        _entity = entity;
        _catalog = catalog;
        _target = target;
        _maxSpeed = maxSpeed;
        _authority = catalog.CreateParty(initialRole, owned);
        _authority.SelectDefense = SelectDefense;
        foreach (int role in owned)
        {
            var member = new Member { Role = role, Guid = catalog.Root(role), Visible = role == initialRole,
                StartedTick = tick };
            Place(member, spawnX, 0, 0, tick);
            _members.Add(role, member);
        }
    }

    internal bool IsAlive(int role) => _authority.Resources(role)[10] > 0;

    private static bool IsPoseFresh(Member member, ulong tick) =>
        (tick - member.LastPoseTick) * WorldSettings.StepUs <= WorldSettings.InputLifetimeMs * 1000;

    internal WorldPose? TargetablePose(ulong tick)
    {
        var member = _members[ActiveRole];
        return IsAlive(member.Role) && IsPoseFresh(member, tick) ? Pose(member) : null;
    }

    public int ActiveRole => _authority.ActiveRole;
    public IEnumerable<int> Roles => _members.Keys;
    public WorldPartyActionState Active => DescribeActive();
    public WorldPartyActionState DescribeActive(uint sequence = 0) => Describe(_members[ActiveRole], sequence);
    public IEnumerable<WorldPartyActionState> Members => _members.Values.Select(member => Describe(member));
    public IEnumerable<WorldPose> VisiblePoses => _members.Values.Where(member => member.Visible).Select(Pose);

    public void Input(WorldPartyInput input, long nowMs, ulong tick)
    {
        if (input.Sequence <= _lastInput || input.Role != ActiveRole ||
            !_members.TryGetValue(input.Role, out var member) || input.Instance != member.Instance ||
            !float.IsFinite(input.RawX) || !float.IsFinite(input.RawY) ||
            Math.Abs(input.RawX) > 1.001 || Math.Abs(input.RawY) > 1.001)
            return;
        _lastInput = input.Sequence;
        if (input.SampledPose is { } pose && pose.Role == member.Role && pose.Instance == member.Instance)
            ApplyPose(pose, tick);
        RefreshTarget(member, tick);
        _authority.ObserveInput(input.Role, input.DefinitionGuid, input.Phase, input.Pressed,
            input.RawX, input.RawY, input.Instance, OnInputClock(input.SampledTimeUs, nowMs), input.Sequence, input.HasSampledPhaseUs ? input.SampledPhaseUs : null, member.Guid, nowMs);
    }

    public WorldPartyActionState Accept(WorldPartyActionIntent intent, ulong tick, long nowMs)
    {
        _members.TryGetValue(intent.Role, out var member);
        var current = member ?? _members[ActiveRole];
        if (intent.Sequence <= _lastIntent)
            return Describe(current, intent.Sequence, true);
        _lastIntent = intent.Sequence;
        if (member == null || !member.Visible || member.Instance != intent.SourceInstance)
            return Describe(current, intent.Sequence, true);

        var elapsed = Phase(member, tick);
        int duration = _catalog.DurationUs(member.Role, member.Guid);
        bool loop = _catalog.Loop(member.Role, member.Guid);
        // 客户端报告片段相位；循环时间轴比较环上的距离。
        long drift = Math.Abs((long)intent.SourcePhaseUs - elapsed);
        if (loop && duration > 0) drift = Math.Min(drift, Math.Abs(duration - drift));
        if (intent.SourcePhaseUs < 0 || intent.SourcePhaseUs > duration)
            return Describe(member, intent.Sequence, true);
        if (drift > SendToleranceUs)
        {
            if (!_authority.UsesWholeRootWindow(member.Role, member.Guid, intent, nowMs))
                return Describe(member, intent.Sequence, true);
            intent = intent.Clone();
            intent.SourcePhaseUs = elapsed;
        }

        if (intent.SourcePose is { } sourcePose && sourcePose.Role == member.Role && sourcePose.Instance == member.Instance)
            ApplyPose(sourcePose, tick);
        _currentTick = tick;
        int previousActive = ActiveRole;
        RefreshTarget(member, tick);
        if (!IsPoseFresh(member, tick) && intent.TargetGuid.Length > 0 &&
            _catalog.HasAction(intent.TargetGuid) && _catalog.Action(intent.TargetGuid).Hits.Samples.Count > 0)
            return Describe(member, intent.Sequence, true);
        if (!_authority.TryAccept(member.Role, member.Guid, elapsed, intent, nowMs, out int entryUs, OnInputClock(intent.DecisionTimeUs, nowMs)))
            return Describe(member, intent.Sequence, true);

        if (intent.TargetGuid.Length > 0)
        {
            member.Guid = intent.TargetGuid;
            member.Instance++;
            if (_parry is { } grant && member.Role == _parryingRole && intent.Trigger == "event:" + Symbol("ParryAidStart"))
                entryUs = grant.EntryUs;
            member.EntryUs = entryUs;
            member.StartedTick = tick;
            member.SkippedUs = 0;
            member.CurrentPhase = entryUs;
            member.ClipYaw.Clear();
            member.HitRounds.Clear();
            member.NextHit = 0;
            var samples = _catalog.Action(member.Guid).Hits.Samples;
            while (member.NextHit < samples.Count && samples[member.NextHit].Time < entryUs) member.NextHit++;
        }
        if (previousActive != ActiveRole)
        {
            var outgoing = _members[previousActive];
            var incoming = _members[ActiveRole];
            if (_catalog.Action(incoming.Guid).Data.Items("beforePlayEvents").Any(e => e.Text("eventName") == "SwitchOutDisableLogic"))
                _authority.PermitExitInterruption(incoming.Role, incoming.Instance, nowMs);
            // 单机队伍切回尚在退场的队员时保留其当前位姿。只有从隐藏状态入场才使用切入偏移。
            var defense = _authority.LastSwitchDefense;
            if (defense != null) outgoing.Visible = false;
            if (defense?.Signal == "ParryAidStart")
            {
                _parry = defense;
                _parryingRole = incoming.Role;
                _authority.SetParryWeight(incoming.Role, defense.Weight);
                var (x, z, yaw) = defense.StartPose;
                Place(incoming, x, z, yaw, tick);
            }
            else if (!incoming.Visible || defense != null)
            {
                _parry = null;
                var spot = SwitchPlacement(outgoing, incoming);
                Place(incoming, spot.X, spot.Z, outgoing.Yaw, tick);
            }
            incoming.Visible = true;
        }
        if (intent.TargetGuid.Length != 0 && member.Role != ActiveRole && member.Guid == _catalog.Root(member.Role))
            member.Visible = false;
        return Describe(member, intent.Sequence);
    }

    private string Symbol(string name) => _catalog.Data.Items("symbols")
        .FirstOrDefault(s => s.Text("type") == "EventDefinition" && s.Text("name") == name).Text("guid");

    // 预警与碰撞均来自地图，不接受来自玩家连接的声明。
    internal void OpenThreat(WorldPartyThreat warning)
    {
        var next = _authority.NextRole(ActiveRole);
        var offer = _threats.Open(warning, _catalog.Definition(next ?? ActiveRole).Data, guid => next.HasValue && _authority.CanUseSkill(next.Value,guid));
        var state = Active;
        state.Threat = offer;
        ResourcesChanged?.Invoke(state);
    }

    internal void CloseThreat(long entity, ulong instance, string clip)
    {
        if (_threats.Remove(entity,instance,clip) is not { } removed) return;
        var state = Active;
        state.Threat = removed;
        ResourcesChanged?.Invoke(state);
    }

    private PartySwitchDefense? SelectDefense(int outgoing, int incoming)
    {
        var m = _members[outgoing];
        return IsPoseFresh(m, _currentTick)
            ? _threats.Select(m.X,m.Z,m.Yaw,_currentTick,_catalog.Definition(incoming).Data) : null;
    }

    private void RefreshTarget(Member member, ulong tick)
    {
        bool fresh = IsPoseFresh(member, tick);
        var distance = fresh ? _target?.Distance(member.X, member.Z, member.TargetLocked) : null;
        member.TargetLocked = distance.HasValue;
        _authority.SetTargetDistance(member.Role, distance, fresh);
    }

    public void Step(ulong tick)
    {
        _currentTick = tick;
        foreach (var expired in _threats.Expired(tick)) CloseThreat(expired.SourceEntityId,expired.SourceInstance,expired.ClipId);
        foreach (var m in _members.Values)
        {
            if (!m.Visible) continue;
            int previous = m.CurrentPhase;
            m.CurrentPhase = Phase(m, tick);
            ResolveHits(m, tick, m.CurrentPhase);
            foreach (var window in _catalog.Action(m.Guid).SkipWindows)
            {
                if (m.CurrentPhase < window.Start || previous >= window.End || !_authority.ConsumeSkip(m.Role)) continue;
                int source = Math.Clamp(m.CurrentPhase, window.Start, window.End);
                int jump = window.End - source;
                m.SkippedUs += jump;
                if (jump > 0)
                {
                    var samples = _catalog.Action(m.Guid).Hits.Samples;
                    while (m.NextHit < samples.Count && samples[m.NextHit].Time < window.End) m.NextHit++;
                }
                m.CurrentPhase = Phase(m, tick);
            }
        }
    }

    // 仅由地图命中裁决调用。攻击方不能通过客户端报文发起伤害或任意直接动作。
    internal PartyHitOutcome ReceiveHit(int role, int effectId, int hitIndex, double attack, float attackerX,
        float attackerZ, float verticalAngle, ulong tick, long nowMs, long attackerEntity = 0, ulong attackerInstance = 0)
    {
        if (!_members.TryGetValue(role, out var member) || !member.Visible ||
            !_catalog.HitEffects.TryGetValue(effectId, out var hitEffect) || _authority.Resources(role)[10] <= 0)
            return PartyHitOutcome.NoHit;
        if (_parry is { } parry && role == _parryingRole && parry.Warning.SourceEntityId == attackerEntity &&
            parry.Warning.SourceInstance == attackerInstance && tick <= parry.Warning.ExpiresTick &&
            _catalog.Action(member.Guid).Data.Items("clips").Any(c => c.Text("type") == "ParryWindowClip" &&
                c.Number("startUs") <= Phase(member,tick) && Phase(member,tick) < c.Number("endUs")))
        {
            string signal = Symbol("ParryAid");
            if (signal.Length != 0)
            {
                _parry = null;
                _authority.GrantEvent(role,signal,nowMs+1000);
                var confirmation = Describe(member,_lastIntent);
                confirmation.GrantedEventGuid = signal;
                ResourcesChanged?.Invoke(confirmation);
                Parried?.Invoke(attackerEntity, _catalog.Definition(role).Data.Field("assistConfig")
                    .Field(parry.Weight == 1 ? "ParryLight" : "ParryHeavy").Number("HitEffectId"));
                return PartyHitOutcome.Parried;
            }
        }
        var definition = _catalog.Definition(role).Data;
        var defense = PartyDefense.At(_catalog, definition, _catalog.Action(member.Guid), Phase(member, tick));
        if (defense.Interception != PartyHitOutcome.Hit) return defense.Interception;
        foreach (var entry in hitEffect.Items("effects"))
        {
            if (entry.Number("EffectTarget") != 1 || !PartyHitTimeline.Applies(entry, hitIndex)) continue;
            switch (entry.Number("EffectType"))
            {
                case 1:
                    _authority.ModifyResource(role, 10, -PartyHitTimeline.Damage(attack, entry, definition.Field("baseStats").Real("def_base")));
                    break;
                case 2:
                    _authority.ModifyResource(role, entry.Number("AttrId"), entry.Real("Value"));
                    break;
            }
        }
        var state = Describe(member, _lastIntent);
        var reaction = hitEffect.Items("effects").FirstOrDefault(e => e.Number("EffectTarget") == 1 &&
            (e.Number("InterruptLevel") > 0 || e.Number("HitReaction") != 0));
        var interrupt = reaction.Number("InterruptLevel");
        if (state.Resources[10] > 0 && interrupt > 0 && interrupt >= defense.Resilience && !defense.SuperArmor)
        {
            double yaw = Math.Atan2(attackerX - member.X, attackerZ - member.Z) * 180 / Math.PI;
            var guid = PartyDefense.Reaction(definition, reaction.Number("HitReaction"), Math.IEEERemainder(yaw-member.Yaw,360), verticalAngle);
            if (guid.Length > 0)
            {
                _authority.GrantDirect(role, guid, nowMs + 1000, member.Instance);
                state.RequestedReactionGuid = guid;
            }
        }
        ResourcesChanged?.Invoke(state);
        return PartyHitOutcome.Hit;
    }

    private void ResolveHits(Member m, ulong tick, int phase)
    {
        if (_target == null) return;
        var action = _catalog.Action(m.Guid);
        var samples = action.Hits.Samples;
        bool changed = false;
        if (m.NextHit >= samples.Count || samples[m.NextHit].Time > phase) return;
        // 在世界线程顺序消费命中 Tick 可见的最后一份记录，晚到样本只影响后续 Tick。
        var pose = m.PoseHistory.Last();
        while (m.NextHit < samples.Count && samples[m.NextHit].Time <= phase)
        {
            var hit = samples[m.NextHit++];
            if (hit.Hit == 0)
            {
                if (!IsPoseFresh(m, tick)) continue;
                m.ClipYaw.TryAdd(hit.Clip, pose.Yaw);
                if (hit.Limit > 0 && m.HitRounds.Count(r => r.Clip == hit.Clip) >= hit.Limit ||
                    !_target.Overlaps(pose.X, pose.Z, pose.Yaw, m.ClipYaw[hit.Clip], hit)) continue;
                m.HitRounds.Add((hit.Clip, hit.Round));
            }
            else if (!m.HitRounds.Contains((hit.Clip, hit.Round))) continue;
            _target.Apply(_entity, m.Role, m.Instance, action.Data.Number("id"), hit, tick,
                Math.Clamp(WorldSettings.StepUs - phase + hit.Time, 0, WorldSettings.StepUs), _authority);
            changed = true;
        }
        if (changed) ResourcesChanged?.Invoke(Describe(m, _lastIntent));
    }

    // 连接归属由 WorldHost 决定。序号和代次属于位姿流，播放实例和时间轴相位独立。
    public void ApplyPose(WorldPartyPoseSample sample, ulong tick)
    {
        if (!_members.TryGetValue(sample.Role, out var member) || !member.Visible ||
            sample.PlacementGeneration != member.Placement.Generation || sample.Sequence <= member.LastSeenPose)
            return;
        member.LastSeenPose = sample.Sequence;
        if (!float.IsFinite(sample.X) || !float.IsFinite(sample.Z) || !float.IsFinite(sample.Yaw) ||
            !_catalog.Bounds.Contains(sample.X, sample.Z))
            return;

        double elapsed = (tick - member.LastPoseTick) * WorldSettings.StepUs / 1_000_000d;
        double credit = Math.Min(_maxSpeed * PoseBurstSeconds, member.TravelCredit + _maxSpeed * elapsed);
        double distance = double.Hypot((double)sample.X - member.X, (double)sample.Z - member.Z);
        if (distance > credit)
        {
            PoseTrace?.Invoke($"role={member.Role} generation={sample.PlacementGeneration} seq={sample.Sequence} distance={distance:F3} limit={credit:F3}");
            return;
        }
        member.TravelCredit = credit - distance;
        member.LastPoseTick = tick;
        member.LastPose = sample.Sequence;
        (member.X, member.Z, member.Yaw) = (sample.X, sample.Z, sample.Yaw % 360);
        RecordPose(member, tick);
    }

    private (float X, float Z) SwitchPlacement(Member outgoing, Member incoming)
    {
        var bounds = _catalog.Bounds;
        float radius = (float)_catalog.Definition(incoming.Role).Data.Real("characterRadius", .5);
        var (sin, cos) = Math.SinCos(outgoing.Yaw * Math.PI / 180);
        var target = _target?.Describe();
        foreach (var offset in _catalog.Data.Items("switchInOffsets"))
        {
            double x = offset.Real("x"), z = offset.Real("z");
            var candidate = (X: outgoing.X + (float)(cos*x + sin*z), Z: outgoing.Z + (float)(cos*z - sin*x));
            if (candidate.X < bounds.MinX + radius || candidate.X > bounds.MaxX - radius ||
                candidate.Z < bounds.MinZ + radius || candidate.Z > bounds.MaxZ - radius) continue;
            if (target is { Hp: > 0 } && double.Hypot(candidate.X - target.X, candidate.Z - target.Z) < target.Radius + radius) continue;
            return candidate;
        }
        return (outgoing.X, outgoing.Z);
    }

    private void Place(Member member, float x, float z, float yaw, ulong tick)
    {
        var bounds = _catalog.Bounds;
        member.X = Math.Clamp(x, bounds.MinX, bounds.MaxX);
        member.Z = Math.Clamp(z, bounds.MinZ, bounds.MaxZ);
        member.Yaw = yaw;
        member.Placement = new() { Generation = member.Placement.Generation + 1, X = member.X, Z = member.Z, Yaw = yaw };
        member.LastPose = 0;
        member.LastPoseTick = tick;
        member.TravelCredit = _maxSpeed * PoseBurstSeconds;
        member.PoseHistory.Clear();
        RecordPose(member, tick);
    }

    private static void RecordPose(Member member, ulong tick)
    {
        if (member.PoseHistory.Count == PoseHistoryLimit) member.PoseHistory.Dequeue();
        member.PoseHistory.Enqueue(new(tick, member.LastPose, member.Placement.Generation, member.X, member.Z, member.Yaw));
    }

    private int Phase(Member member, ulong tick)
    {
        long t = (long)(tick - member.StartedTick) * WorldSettings.StepUs + member.EntryUs + member.SkippedUs;
        int d = _catalog.DurationUs(member.Role, member.Guid);
        return d > 0 && _catalog.Loop(member.Role, member.Guid) ? (int)(t % d) : (int)Math.Min(t, d);
    }

    private WorldPose Pose(Member member) => new() { EntityId = _entity, X = member.X, Z = member.Z,
        YawDegrees = member.Yaw, PartyInstance = member.Instance, PartyRole = member.Role,
        LastProcessedInput = member.LastPose, PartyPhaseUs = member.CurrentPhase,
        PlacementGeneration = member.Placement.Generation, PartySkippedUs = member.SkippedUs };

    private WorldPartyActionState Describe(Member m, uint seq = 0, bool rejected = false)
    {
        var state = new WorldPartyActionState
        {
            EntityId = _entity, Role = m.Role, ActionGuid = m.Guid, Instance = m.Instance,
            Tick = m.StartedTick, EntryUs = m.EntryUs, ActiveRole = ActiveRole, Visible = m.Visible,
            Sequence = seq, Rejected = rejected, Pose = Pose(m), Placement = m.Placement, SkippedUs = m.SkippedUs
        };
        foreach (var (attribute, amount) in _authority.Resources(m.Role)) state.Resources.Add(attribute, amount);
        return state;
    }
}
