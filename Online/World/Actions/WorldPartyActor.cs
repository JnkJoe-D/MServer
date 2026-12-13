using System.Numerics;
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
        public ulong ExitDeadline;
        public bool PlayingExit;
        public string PendingLaunchReaction = "";
        public ulong QuickAidUntilTick;

        public int NextHit;
        public readonly Dictionary<string,float> ClipYaw = [];
        public readonly HashSet<(string Clip, int Round, long Target)> HitRounds = [];
    }

    private readonly record struct PoseRecord(ulong Tick, uint Sequence, uint Generation, float X, float Z, float Yaw);
    private const int PoseHistoryLimit = 8;
    private const int SendToleranceUs = 250_000;
    private const double PoseBurstSeconds = .35;
    private const int LaunchReaction = 50;
    private readonly double _maxSpeed;
    private readonly long _entity;
    private readonly PartyActionCatalog _catalog;
    private readonly PartyActionAuthority _authority;
    private readonly IPartyCombatTarget? _target;
    private readonly string _parryStartTrigger;
    private readonly string _switchInEvent, _switchOutEvent, _fallbackEvent;
    private PartySwitchOutcome _switchOutcome;
    private WorldPartyThreatKey? _switchThreat;
    private readonly PartyThreats _threats = new();
    private ulong _currentTick;
    private PartySwitchDefense? _parry;
    private int _parryingRole;
    internal event Action<long, int>? Parried;
    public event Action<WorldPartyActionState>? ResourcesChanged;
    internal event Action<WorldPartyActionState>? ActionChanged;
    internal Action<string>? PoseTrace;
    internal Action<string>? ParryTrace;
    private uint _parrySwitchSequence;
    private readonly Dictionary<int, Member> _members = new();
    private ulong _resourceTick;
    private uint _lastIntent, _lastInput;
    private (uint Sequence, int Role, string Definition, long ReceivedMs)? _switchPress;
    private long? _clockOffsetUs;
    // 输入在 Unity 的真实时间域记录。保留同一可靠批次中各个按键的间隔，
    // 同时用服务器收包时刻限制客户端时钟能够影响裁决的范围。
    private long OnInputClock(long clientUs, long arrivalMs)
    {
        if (clientUs <= 0 || clientUs > long.MaxValue / 4) return arrivalMs;
        _clockOffsetUs ??= arrivalMs * 1000 - clientUs;
        return Math.Clamp((clientUs + _clockOffsetUs.Value) / 1000, arrivalMs - SendToleranceUs / 1000, arrivalMs + SendToleranceUs / 1000);
    }

    public WorldPartyActor(long entity, int initialRole, IReadOnlyDictionary<int, int> levels, PartyActionCatalog catalog,
        ulong tick, float spawnX, IPartyCombatTarget? target = null,
        double maxSpeed = WorldSettings.PlayerMaxSpeed)
    {
        _resourceTick = tick;
        _entity = entity;
        _catalog = catalog;
        _target = target;
        _maxSpeed = maxSpeed;
        _authority = catalog.CreateParty(initialRole, levels);
        _parryStartTrigger = "event:" + Symbol("ParryAidStart");
        _switchInEvent = Symbol("SwitchIn");
        _switchOutEvent = Symbol("SwitchOut");
        _fallbackEvent = Symbol("FallbackEvasionIn");
        _authority.SelectDefense = SelectDefense;
        foreach (int role in _authority.Roles)
        {
            var member = new Member { Role = role, Guid = catalog.Root(role), Visible = role == initialRole,
                StartedTick = tick };
            Place(member, spawnX, 0, 0, tick);
            _members.Add(role, member);
        }
    }

    internal bool IsAlive(int role) => _authority.IsAlive(role);
    internal PartyRoleStats Stats(int role) => _authority.Stats(role);
    internal bool CanBeHit(int role) => IsAlive(role) && !_members[role].PlayingExit;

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
    internal WorldPartyActionState DescribeSwitchIncoming(uint sequence)
    {
        var state = DescribeActive(sequence);
        state.SwitchOutcome = _switchOutcome;
        state.SwitchThreat = _switchThreat;
        return state;
    }
    public IEnumerable<WorldPartyActionState> Members => _members.Values.Select(member => Describe(member));
    public IEnumerable<WorldPose> VisiblePoses => _members.Values.Where(member => member.Visible).Select(Pose);

    private bool IsSwitchInput(string guid) => _catalog.Symbol(guid).Text("name") is "SwitchNext" or "SwitchPre";

    private static long WorldTimeMs(ulong tick) => (long)tick * WorldSettings.StepUs / 1000;

    public void Input(WorldPartyInput input, long nowMs, ulong tick)
    {
        bool switchPress = input.Phase == 0 && input.Pressed && IsSwitchInput(input.DefinitionGuid);
        bool trace = ParryTrace != null && switchPress;
        if (trace)
            ParryTrace?.Invoke($"input seq={input.Sequence} role={input.Role} active={ActiveRole} source={input.Instance} confirmed={Active.Instance} tick={tick} recvMs={nowMs} clientUs={input.SampledTimeUs} phaseUs={input.SampledPhaseUs}");
        if (input.Sequence <= _lastInput || input.Role != ActiveRole ||
            !_members.TryGetValue(input.Role, out var member) || (!switchPress && input.Instance != member.Instance) ||
            !float.IsFinite(input.RawX) || !float.IsFinite(input.RawY) ||
            Math.Abs(input.RawX) > 1.001 || Math.Abs(input.RawY) > 1.001)
        {
            if (trace)
                ParryTrace?.Invoke($"input-rejected seq={input.Sequence} lastInput={_lastInput} tick={tick}");
            return;
        }
        _lastInput = input.Sequence;
        if (switchPress) _switchPress = (input.Sequence, input.Role, input.DefinitionGuid, nowMs);
        if (input.SampledPose is { } pose && pose.Role == member.Role && pose.Instance == member.Instance)
            ApplyPose(pose, tick);
        if (switchPress) return;
        RefreshTarget(member, tick);
        _authority.ObserveInput(input.Role, input.DefinitionGuid, input.Phase, input.Pressed,
            input.RawX, input.RawY, input.Instance, OnInputClock(input.SampledTimeUs, nowMs), input.Sequence, input.HasSampledPhaseUs ? input.SampledPhaseUs : null, member.Guid, WorldTimeMs(tick));
    }

    public WorldPartyActionState Accept(WorldPartyActionIntent intent, ulong tick, long nowMs)
    {
        _members.TryGetValue(intent.Role, out var member);
        var current = member ?? _members[ActiveRole];
        bool switching = intent.Trigger == "party-switch";
        bool trace = ParryTrace != null && (switching || intent.Trigger == _parryStartTrigger ||
            intent.Trigger.StartsWith("input:", StringComparison.Ordinal) && IsSwitchInput(intent.Trigger[6..]));
        void Trace(string detail)
        {
            if (trace)
                ParryTrace?.Invoke($"intent seq={intent.Sequence} input={intent.InputSequence} tick={tick} recvMs={nowMs} {detail}");
        }
        WorldPartyActionState Reject(string reason)
        {
            Trace($"rejected reason={reason}");
            return Describe(current, intent.Sequence, true);
        }

        if (trace) Trace($"received trigger={intent.Trigger} route={intent.RouteKey} role={intent.Role} active={ActiveRole} source={intent.SourceInstance} confirmed={current.Instance} guid={current.Guid} sourceUs={intent.SourcePhaseUs} decisionUs={intent.DecisionTimeUs}");
        if (intent.Sequence <= _lastIntent)
            return Reject("old-sequence");
        _lastIntent = intent.Sequence;

        if (member == null) return Reject("unknown-member");
        if (!member.Visible) return Reject("member-hidden");
        if (!switching && member.Instance != intent.SourceInstance) return Reject("source-instance");
        if (intent.Trigger == _parryStartTrigger || intent.Trigger.StartsWith("event:", StringComparison.Ordinal) &&
            (intent.Trigger[6..] == _switchInEvent || intent.Trigger[6..] == _switchOutEvent || intent.Trigger[6..] == _fallbackEvent))
            return Reject("switch-playback-is-world-controlled");

        int previousActive = ActiveRole;
        string quickAidAction = "";
        _currentTick = tick;
        if (switching)
        {
            if (_switchPress is not { } press || press.Sequence != intent.InputSequence ||
                press.Role != member.Role || nowMs - press.ReceivedMs > 250)
                return Reject("switch-input-not-correlated");
            _switchPress = null;
            if (_catalog.Symbol(press.Definition).Text("name") == "SwitchNext" &&
                QuickAidUntil(member) > tick && member.Instance == intent.SourceInstance)
                quickAidAction = NextQuickAidAction(member);
            bool quickAid = quickAidAction.Length != 0;
            if (!_authority.TryAcceptPartySwitch(member.Role, press.Definition, quickAid ? null : intent.SwitchThreat,
                intent.SwitchPressTick, nowMs, quickAid))
                return Reject("switch-role-or-cooldown");
        }
        else
        {
            var elapsed = Phase(member, tick);
            int duration = _catalog.DurationUs(member.Role, member.Guid);
            bool loop = _catalog.Loop(member.Role, member.Guid);
            // 客户端报告片段相位；循环时间轴比较环上的距离。
            long drift = Math.Abs((long)intent.SourcePhaseUs - elapsed);
            if (loop && duration > 0) drift = Math.Min(drift, Math.Abs(duration - drift));
            if (intent.SourcePhaseUs < 0 || intent.SourcePhaseUs > duration)
                return Reject($"phase-out-of-range durationUs={duration}");
            if (drift > SendToleranceUs)
            {
                if (!_authority.UsesWholeRootWindow(member.Role, member.Guid, intent, nowMs))
                    return Reject($"phase-drift serverPhaseUs={elapsed} driftUs={drift}");
                intent = intent.Clone();
                intent.SourcePhaseUs = elapsed;
            }

            if (intent.SourcePose is { } sourcePose && sourcePose.Role == member.Role && sourcePose.Instance == member.Instance)
                ApplyPose(sourcePose, tick);
            RefreshTarget(member, tick);
            if (!IsPoseFresh(member, tick) && intent.TargetGuid.Length > 0 &&
                _catalog.HasAction(intent.TargetGuid) && _catalog.Action(intent.TargetGuid).Hits.Samples.Count > 0)
                return Reject("pose-stale-for-action");
            if (!_authority.TryAccept(member.Role, member.Guid, elapsed, intent, nowMs, out int entryUs,
                OnInputClock(intent.DecisionTimeUs, nowMs), trace ? Trace : null, WorldTimeMs(tick)))
                return Reject("route-arbitration");

            if (intent.TargetGuid.Length > 0)
                BeginAction(member, intent.TargetGuid, entryUs, tick);
        }
        if (previousActive != ActiveRole)
        {
            var outgoing = _members[previousActive];
            var incoming = _members[ActiveRole];
            var defense = _authority.LastSwitchDefense;
            bool quickAid = quickAidAction.Length != 0;
            bool resume = incoming.Visible && !incoming.PlayingExit && defense == null && !quickAid;
            bool place = !incoming.Visible || defense != null || quickAid;
            _switchThreat = defense != null ? intent.SwitchThreat : null;
            incoming.ExitDeadline = 0;
            incoming.PlayingExit = false;
            _authority.FinishExit(incoming.Role, _switchOutEvent);
            _parry = null;
            if (defense != null || quickAid) Retire(outgoing, tick, nowMs);
            else
            {
                outgoing.ExitDeadline = tick + (ulong)(2500 * 1000 / WorldSettings.StepUs);
                TryStartExit(outgoing, tick, nowMs);
            }
            if (quickAid)
            {
                _switchOutcome = PartySwitchOutcome.QuickAid;
                var spot = SwitchPlacement(outgoing, incoming);
                Place(incoming, spot.X, spot.Z, outgoing.Yaw, tick);
                int entry = Math.Max(0, _catalog.Action(incoming.Guid).Transitions
                    .GetValueOrDefault(quickAidAction).Number("entryUs"));
                _authority.RecordActionStart(incoming.Role, incoming.Guid, quickAidAction, nowMs);
                BeginAction(incoming, quickAidAction, entry, tick);
            }
            else if (defense?.Signal == "ParryAidStart" &&
                _authority.TryStartParryAction(incoming.Role, incoming.Guid, defense.StartAction, nowMs))
            {
                _switchOutcome = PartySwitchOutcome.Parry;

                _parry = defense;
                _parryingRole = incoming.Role;
                _parrySwitchSequence = intent.Sequence;
                _authority.SetParryWeight(incoming.Role, defense.Weight);
                BeginAction(incoming, defense.StartAction, defense.EntryUs, tick);
                var (x, z, yaw) = defense.StartPose;
                Place(incoming, x, z, yaw, tick);
                if (trace) Trace($"parry-start role={incoming.Role} action={incoming.Guid} instance={incoming.Instance} entryUs={defense.EntryUs} impact={defense.Warning.ImpactTick} expires={defense.Warning.ExpiresTick} enemy={defense.Warning.SourceEntityId}/{defense.Warning.SourceInstance} clip={defense.Warning.ClipId} placement={incoming.Placement.Generation} x={x:F2} z={z:F2}");
            }
            else
            {
                _switchOutcome = defense == null ? PartySwitchOutcome.Normal : PartySwitchOutcome.Evasion;
                if (place)
                {
                    var spot = SwitchPlacement(outgoing, incoming);
                    Place(incoming, spot.X, spot.Z, outgoing.Yaw, tick);
                }
                if (!resume)
                {
                    string signal = _switchOutcome == PartySwitchOutcome.Evasion ? _fallbackEvent : _switchInEvent;
                    if (!TryStartSwitchAction(incoming, signal, tick, nowMs))
                    {
                        ResetAction(incoming, tick, nowMs);
                        TryStartSwitchAction(incoming, signal, tick, nowMs);
                    }
                }
            }
            incoming.Visible = true;
            if (trace) Trace($"switch-accepted from={previousActive} to={ActiveRole} defense={defense?.Signal ?? "normal"} action={incoming.Guid} instance={incoming.Instance}");
        }
        else if (trace) Trace($"accepted-without-switch active={ActiveRole}");
        if (intent.TargetGuid.Length != 0 && member.Role != ActiveRole && member.Guid == _catalog.Root(member.Role))
            Retire(member, tick, nowMs);
        return Describe(member, intent.Sequence);
    }

    private bool TryStartSwitchAction(Member member, string signal, ulong tick, long nowMs)
    {
        if (!_authority.TryStartSwitchAction(member.Role, member.Guid, member.Instance, Phase(member, tick), signal,
            nowMs, out string target, out int entryUs)) return false;
        BeginAction(member, target, entryUs, tick);
        return true;
    }

    private bool TryStartExit(Member member, ulong tick, long nowMs)
    {
        if (member.PlayingExit || !TryStartSwitchAction(member, _switchOutEvent, tick, nowMs)) return false;
        member.PlayingExit = true;
        int remaining = _catalog.DurationUs(member.Role, member.Guid) - member.EntryUs;
        ulong finish = tick + (ulong)((Math.Max(0, remaining) + WorldSettings.StepUs - 1) / WorldSettings.StepUs);
        member.ExitDeadline = Math.Min(member.ExitDeadline, finish);
        return true;
    }

    private void ResetAction(Member member, ulong tick, long nowMs)
    {
        string root = _catalog.Root(member.Role);
        if (member.Guid == root) return;
        int entry = Math.Max(0, _catalog.Action(member.Guid).Transitions.GetValueOrDefault(root).Number("entryUs"));
        _authority.RecordActionStart(member.Role, member.Guid, root, nowMs);
        BeginAction(member, root, entry, tick);
    }

    private void Retire(Member member, ulong tick, long nowMs)
    {
        member.ExitDeadline = 0;
        member.PlayingExit = false;
        member.PendingLaunchReaction = "";
        member.QuickAidUntilTick = 0;
        member.Visible = false;
        ResetAction(member, tick, nowMs);
        _authority.FinishExit(member.Role, _switchOutEvent);
    }

    private void BeginAction(Member member, string action, int entryUs, ulong tick)
    {
        int remaining = _catalog.DurationUs(member.Role, action) - entryUs;
        int windowUs = Math.Min(remaining, _catalog.Data.Number("quickAidWindowUs"));
        member.QuickAidUntilTick = action == member.PendingLaunchReaction && windowUs > 0
            ? tick + (ulong)Math.Max(1, (windowUs + WorldSettings.StepUs - 1) / WorldSettings.StepUs)
            : 0;
        member.PendingLaunchReaction = "";
        member.Guid = action;
        member.Instance++;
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

    private string Symbol(string name) => _catalog.Data.Items("symbols")
        .FirstOrDefault(s => s.Text("type") == "EventDefinition" && s.Text("name") == name).Text("guid");

    private string NextQuickAidAction(Member member)
    {
        if (_authority.NextRole(member.Role) is not int role) return "";
        var definition = _catalog.Definition(role);
        string action = definition.Data.Text("quickAidActionGuid");
        return definition.Actions.Contains(action) ? action : "";
    }

    private ulong QuickAidUntil(Member member) =>
        member.QuickAidUntilTick != 0 && member.Role == ActiveRole &&
        IsAlive(member.Role) && NextQuickAidAction(member).Length != 0
            ? member.QuickAidUntilTick : 0;

    // 预警与碰撞均来自地图，不接受来自玩家连接的声明。
    internal void OpenThreat(WorldPartyThreat warning, ulong tick = 0)
    {
        var next = _authority.NextRole(ActiveRole);
        var offer = _threats.Open(warning, _catalog.Definition(next ?? ActiveRole).Data,
            guid => next.HasValue && _authority.CanUseSkill(next.Value, guid), tick);
        var state = Active;
        state.Threat = offer;
        ParryTrace?.Invoke($"warning-open enemy={offer.SourceEntityId}/{offer.SourceInstance} clip={offer.ClipId} impact={offer.ImpactTick} expires={offer.ExpiresTick} signal={offer.Signal} active={ActiveRole}");
        ResourcesChanged?.Invoke(state);
    }

    internal void CloseThreat(long entity, ulong instance, string clip)
    {
        if (_threats.Remove(entity,instance,clip) is not { } removed) return;
        var state = Active;
        state.Threat = removed;
        ParryTrace?.Invoke($"warning-close enemy={entity}/{instance} clip={clip} lastPartyTick={_currentTick}");
        ResourcesChanged?.Invoke(state);
    }

    internal ulong SettlementTick(long enemy, ulong instance, ulong tick) => _threats.SettlementTick(enemy, instance, tick);

    private PartySwitchDefense? SelectDefense(int outgoing, int incoming, WorldPartyThreatKey warning, ulong pressedTick)
    {
        var m = _members[outgoing];
        if (!IsPoseFresh(m, _currentTick))
        {
            ParryTrace?.Invoke($"defense-unavailable reason=stale-pose tick={_currentTick} lastPoseTick={m.LastPoseTick} role={outgoing}");
            return null;
        }
        var definition = _catalog.Definition(incoming).Data;
        var start = definition.Field("assistConfig").Text("ParryStartAction");
        int windowStart = 0;
        if (_authority.CanUseSkill(incoming, start))
        {
            var window = _catalog.Action(start).Data.Items("clips").FirstOrDefault(c => c.Text("type") == "ParryWindowClip");
            if (window.ValueKind == System.Text.Json.JsonValueKind.Object) windowStart = window.Number("startUs");
            else start = "";
        }
        else start = "";
        var assist = definition.Field("assistConfig");
        return _threats.Select(m.X, m.Z, m.Yaw, _currentTick, definition, start, windowStart, warning, pressedTick,
            weight => _authority.CanUseSkill(incoming, assist.Field(weight == 1 ? "ParryLight" : "ParryHeavy").Text("Action")), ParryTrace);
    }

    private void RefreshTarget(Member member, ulong tick)
    {
        bool fresh = IsPoseFresh(member, tick);
        var distance = fresh ? _target?.Distance(member.X, member.Z, member.TargetLocked) : null;
        member.TargetLocked = distance.HasValue;
        _authority.SetTargetDistance(member.Role, distance, fresh);
    }

    internal void AdvanceResources(ulong tick)
    {
        if (tick <= _resourceTick) return;
        _authority.AdvanceResources(tick - _resourceTick);
        _resourceTick = tick;
    }

    public void Step(ulong tick, long nowMs)
    {
        AdvanceResources(tick);
        _currentTick = tick;
        foreach (var expired in _threats.Expired(tick)) CloseThreat(expired.SourceEntityId,expired.SourceInstance,expired.ClipId);
        if (_parry is { } pending && tick >= PartyThreats.SettlementTick(pending.Warning.ImpactTick))
        {
            _parry = null;
            var role = _members[_parryingRole];
            ParryTrace?.Invoke($"parry-expired switchSeq={_parrySwitchSequence} tick={tick} impact={pending.Warning.ImpactTick} role={role.Role} action={role.Guid} visible={role.Visible}");
            if (role.Visible && role.Guid == pending.StartAction)
            {
                string root = _catalog.Root(role.Role);
                int entry = Math.Max(0, _catalog.Action(role.Guid).Transitions.GetValueOrDefault(root).Number("entryUs"));
                _authority.RecordActionStart(role.Role, role.Guid, root, nowMs);
                BeginAction(role, root, entry, tick);
                ActionChanged?.Invoke(Describe(role, _lastIntent));
            }
        }
        foreach (var m in _members.Values)
        {
            if (!m.Visible) continue;
            if (m.ExitDeadline != 0 && tick >= m.ExitDeadline)
            {
                Retire(m, tick, nowMs);
                ActionChanged?.Invoke(Describe(m, _lastIntent));
                continue;
            }
            if (m.ExitDeadline != 0 && TryStartExit(m, tick, nowMs))
                ActionChanged?.Invoke(Describe(m, _lastIntent));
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
    internal PartyHitOutcome ReceiveHit(int role, int effectId, int hitIndex, double attack, Vector2 towardsSource,
        ulong tick, long nowMs, long attackerEntity, ulong attackerInstance)
    {
        if (!_members.TryGetValue(role, out var member) || !member.Visible || member.PlayingExit ||
            !_catalog.HitEffects.TryGetValue(effectId, out var hitEffect) || !_authority.IsAlive(role))
            return PartyHitOutcome.NoHit;
        if (TryResolveParry(role, attackerEntity, attackerInstance, tick, nowMs)) return PartyHitOutcome.Parried;
        var definition = _catalog.Definition(role).Data;
        var defense = PartyDefense.At(_catalog, definition, _catalog.Action(member.Guid), Phase(member, tick));
        if (defense.Interception != PartyHitOutcome.Hit) return defense.Interception;
        int reaction = 0;
        foreach (var entry in hitEffect.Items("effects"))
        {
            if (entry.Number("EffectTarget") != 1 || !PartyHitTimeline.Applies(entry, hitIndex)) continue;
            switch (entry.Number("EffectType"))
            {
                case 1:
                    _authority.ModifyResource(role, 10, -PartyHitTimeline.Damage(attack, entry, _authority.Stats(role).Defense));
                    break;
                case 2:
                    _authority.ModifyResource(role, entry.Number("AttrId"), entry.Real("Value"));
                    break;
            }
            int interrupt = entry.Number("InterruptLevel");
            if (interrupt > 0 && interrupt >= defense.Resilience && !defense.SuperArmor)
                reaction = entry.Number("HitReaction");
        }
        var state = Describe(member, _lastIntent);
        if (state.Resources[10] > 0 && reaction != 0)
        {
            var guid = PartyDefense.Reaction(definition, reaction, towardsSource, member.Yaw, out float yaw);
            if (guid.Length > 0)
            {
                member.PendingLaunchReaction = reaction == LaunchReaction ? guid : "";
                _authority.GrantDirect(role, guid, nowMs + 1000, member.Instance);
                state.RequestedReactionGuid = guid;
                state.Pose.YawDegrees = yaw;
            }
        }
        ResourcesChanged?.Invoke(state);
        return PartyHitOutcome.Hit;
    }

    // 落点或本机位移采样晚到时，已确认的接刀仍在原攻击的命中帧结算。
    internal bool TryResolveParry(int role, long attackerEntity, ulong attackerInstance, ulong tick, long nowMs)
    {
        if (_parry is not { } parry) return false;
        void Trace(string result) => ParryTrace?.Invoke($"parry-hit switchSeq={_parrySwitchSequence} tick={tick} impact={parry.Warning.ImpactTick} role={role} active={ActiveRole} enemy={attackerEntity}/{attackerInstance} expected={parry.Warning.SourceEntityId}/{parry.Warning.SourceInstance} {result}");

        if (role != _parryingRole || role != ActiveRole ||
            parry.Warning.SourceEntityId != attackerEntity || parry.Warning.SourceInstance != attackerInstance ||
            tick < parry.Warning.ImpactTick || tick > PartyThreats.SettlementTick(parry.Warning.ImpactTick))
        {
            if (tick == parry.Warning.ImpactTick || attackerEntity == parry.Warning.SourceEntityId)
                Trace("rejected reason=contract-mismatch");
            return false;
        }

        var member = _members[role];
        if (!member.Visible || member.Guid != parry.StartAction || !IsAlive(role))
        {
            Trace($"rejected reason=member-state action={member.Guid} visible={member.Visible}");
            return false;
        }
        int phase = Phase(member, tick);

        var entry = _catalog.Definition(role).Data.Field("assistConfig").Field(parry.Weight == 1 ? "ParryLight" : "ParryHeavy");
        string follow = entry.Text("Action");
        if (!_authority.TryStartParryAction(role, member.Guid, follow, nowMs))
        {
            Trace($"rejected reason=followup-requirements action={follow} phaseUs={phase}");
            return false;
        }

        Trace($"success weight={parry.Weight} follow={follow} phaseUs={phase} assist={_authority.Resources(role)[300]}");

        int entryUs = Math.Max(0, _catalog.Action(member.Guid).Transitions.GetValueOrDefault(follow).Number("entryUs"));
        _parry = null;
        BeginAction(member, follow, entryUs, tick);
        ActionChanged?.Invoke(Describe(member, _lastIntent));
        Parried?.Invoke(attackerEntity, entry.Number("HitEffectId"));
        return true;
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
            var target = _target.Describe();
            if (hit.Hit == 0)
            {
                if (!IsPoseFresh(m, tick)) continue;
                m.ClipYaw.TryAdd(hit.Clip, pose.Yaw);
                if (hit.Limit > 0 && m.HitRounds.Count(r => r.Clip == hit.Clip) >= hit.Limit ||
                    !_target.Overlaps(pose.X, pose.Z, pose.Yaw, m.ClipYaw[hit.Clip], hit)) continue;
                m.HitRounds.Add((hit.Clip, hit.Round, target.EntityId));
            }
            else if (!m.HitRounds.Contains((hit.Clip, hit.Round, target.EntityId))) continue;
            var direction = PartyDefense.TowardsHitSource(pose.X, pose.Z, pose.Yaw, m.ClipYaw[hit.Clip], target.X, target.Z, hit);
            _target.Apply(_entity, m.Role, m.Instance, action.Data.Number("id"), hit, tick,
                Math.Clamp(WorldSettings.StepUs - phase + hit.Time, 0, WorldSettings.StepUs), _authority, direction);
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
            Sequence = seq, Rejected = rejected, Pose = Pose(m), Placement = m.Placement, SkippedUs = m.SkippedUs,
            ExitPlaying = m.PlayingExit,
            QuickAidUntilTick = QuickAidUntil(m)
        };
        _authority.WriteEvadeState(m.Role, state);
        foreach (var (attribute, amount) in _authority.Resources(m.Role)) state.Resources.Add(attribute, amount);
        return state;
    }
}
