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
        public ulong LastPerfectEvade;
        public ulong StartedTick;
        public long DelayUs, StartDelayUs;
        public readonly HitStopClock HitStops = new();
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
        public long ExitDelayUs;
        public bool PlayingExit;
        public bool PendingAttackExit;
        public bool HideOnExit;
        public string PendingLaunchReaction = "";
        public ulong QuickAidUntilTick;

        public int NextHit;
        public readonly Dictionary<string, (Vector2 Position, long? Target)> PathOrigins = [];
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
    internal Action<string>? InheritedRouteRejected;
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

    internal WorldChainAttack? Chains { get; init; }
    internal IEnumerable<WorldPartyActor>? Parties { get; init; }
    internal long EntityId => _entity;
    private bool ChoosingChain => Chains?.Window?.OwnerEntity == _entity;

    internal int[] ChainCandidates() => _authority.Roles.Where(role =>
    {
        if (role == ActiveRole || !IsAlive(role)) return false;
        string action = _catalog.Definition(role).Data.Text("chainAttackActionGuid");
        return action.Length != 0 && _authority.CanUseSkill(role, action);
    }).ToArray();

    internal void ClearChainInput()
    {
        _switchPress = null;
        _authority.ClearChainInput();
    }

    internal void AdvanceActionClocks(PartyChainWindow? window, ulong tick)
    {
        foreach (var member in _members.Values)
        {
            long step = WorldSettings.StepUs;
            if (window != null && window.OwnerEntity == _entity && member.Role == ActiveRole &&
                ActiveRole == window.OwnerRole && tick > window.StartTick && tick <= window.DeadlineTick)
                step = step * window.ScalePermille / 1000;
            long advanced = member.HitStops.Advance(WorldSettings.StepUs, step);
            member.DelayUs += WorldSettings.StepUs - advanced;
            if (member.ExitDeadline == 0 || advanced == step) continue;
            // 退场兜底与切出事件授权一起延长。累加不足一个世界步的顿帧，避免逐击向上取整。
            member.ExitDelayUs += step - advanced;
            if (member.ExitDelayUs >= WorldSettings.StepUs)
            {
                member.ExitDelayUs -= WorldSettings.StepUs;
                member.ExitDeadline++;
                _authority.ExtendAttackExit(member.Role, _switchOutEvent, WorldSettings.StepUs / 1000);
            }
        }
    }

    // 仅在命中通过防御裁决后调用。远端由累计扣时插值，本机按可靠通知驱动角色时钟。
    internal void StopOnContact(int role, HitStopSpec stop)
    {
        if (stop.DurationUs <= 0) return;
        var member = _members[role];
        member.HitStops.Add(stop);
        if (_target is WorldEnemy enemy) enemy.AddHitStop(stop);
        ResourcesChanged?.Invoke(new WorldPartyActionState
        {
            EntityId = _entity, Role = role, ActiveRole = ActiveRole, Instance = member.Instance,
            HitStop = new WorldPartyHitStop { DurationUs = stop.DurationUs, Scale = stop.Scale }
        });
    }

    internal bool TryStartChain(int role, WorldCombatTarget target, ulong tick, long nowMs,
        IEnumerable<WorldPartyActor> parties)
    {
        if (!_members.TryGetValue(role, out var incoming)) return false;
        var outgoing = _members[ActiveRole];
        string action = _catalog.Definition(role).Data.Text("chainAttackActionGuid");
        if (!TryTargetSide(outgoing, incoming, target, parties, out var spot)) return false;
        if (!_authority.TryCommitChain(role, incoming.Guid, action, nowMs)) return false;

        _parry = null;
        _switchThreat = null;
        _switchPress = null;
        _switchOutcome = PartySwitchOutcome.ChainAttack;
        if (DelaysAttackExit(outgoing, tick))
        {
            outgoing.PendingAttackExit = true;
            outgoing.HideOnExit = true;
            ScheduleAttackExit(outgoing, tick, nowMs);
        }
        else Retire(outgoing, tick, nowMs);
        _authority.FinishExit(role, _switchOutEvent);
        incoming.PendingAttackExit = false;
        incoming.HideOnExit = false;
        incoming.ExitDeadline = 0;
        incoming.PlayingExit = false;
        incoming.Visible = true;
        Place(incoming, spot.X, spot.Z, spot.Yaw, tick);
        BeginAction(incoming, action, 0, tick);
        RefreshTarget(incoming, tick);
        return true;
    }

    internal void PublishChainSwitch(int outgoing)
    {
        var state = Describe(_members[outgoing], _lastIntent);
        state.SwitchIncoming = DescribeSwitchIncoming(_lastIntent);
        ActionChanged?.Invoke(state);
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

    private bool IsChainConflict(string guid) => _catalog.Symbol(guid).Text("name") is
        "SwitchNext" or "SwitchPre" or "LightAttack" or "Evade" or "SpecialSkill" or "Ultimate";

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
        if (input.SampledPose is { } pose && pose.Role == member.Role && pose.Instance == member.Instance)
            ApplyPose(pose, tick);
        if (ChoosingChain && IsChainConflict(input.DefinitionGuid)) return;
        if (switchPress)
        {
            _switchPress = (input.Sequence, input.Role, input.DefinitionGuid, nowMs);
            return;
        }
        RefreshTarget(member, tick);
        _authority.ObserveInput(input.Role, input.DefinitionGuid, input.Phase, input.Pressed,
            input.RawX, input.RawY, input.Instance, OnInputClock(input.SampledTimeUs, nowMs), input.Sequence, input.HasSampledPhaseUs ? input.SampledPhaseUs : null, member.Guid, WorldTimeMs(tick),
            input.HasCounterAgeMs ? input.CounterAgeMs : null);
    }

    public WorldPartyActionState Accept(WorldPartyActionIntent intent, ulong tick, long nowMs)
    {
        _members.TryGetValue(intent.Role, out var member);
        var current = member ?? _members[ActiveRole];
        bool switching = intent.Trigger == "party-switch";
        bool trace = ParryTrace != null && (switching || intent.Trigger == _parryStartTrigger ||
            intent.Trigger.StartsWith("input:", StringComparison.Ordinal) && IsSwitchInput(intent.Trigger[6..]));
        bool inherited = InheritedRouteRejected != null && _catalog.Action(current.Guid).Data.Number("inheritMode") != 0;
        string? routeFailure = null;
        void Trace(string detail)
        {
            if (trace)
                ParryTrace?.Invoke($"intent seq={intent.Sequence} input={intent.InputSequence} tick={tick} recvMs={nowMs} {detail}");
        }
        void RouteFailure(string detail)
        {
            routeFailure = detail;
            Trace(detail);
        }
        WorldPartyActionState Reject(string reason)
        {
            if (inherited)
                InheritedRouteRejected?.Invoke($"seq={intent.Sequence} input={intent.InputSequence} source={current.Guid}/{current.Instance} route={intent.RouteKey} target={intent.TargetGuid} phaseUs={intent.SourcePhaseUs} reason={reason} {routeFailure}");
            Trace($"rejected reason={reason}");
            var rejected = Describe(current, intent.Sequence, true);
            rejected.RejectionDetail = $"reason={reason} input={intent.InputSequence} route={intent.RouteKey} target={intent.TargetGuid} phaseUs={intent.SourcePhaseUs} {routeFailure}";
            return rejected;
        }

        if (trace) Trace($"received trigger={intent.Trigger} route={intent.RouteKey} role={intent.Role} active={ActiveRole} source={intent.SourceInstance} confirmed={current.Instance} guid={current.Guid} sourceUs={intent.SourcePhaseUs} decisionUs={intent.DecisionTimeUs}");
        if (intent.Sequence <= _lastIntent)
            return Reject("old-sequence");
        _lastIntent = intent.Sequence;

        if (member == null) return Reject("unknown-member");
        if (ChoosingChain && (switching || intent.Trigger.StartsWith("input:", StringComparison.Ordinal) &&
            IsChainConflict(intent.Trigger[6..])))
            return Reject("chain-choice-pending");
        if (!member.Visible) return Reject("member-hidden");
        if (!switching && member.Instance != intent.SourceInstance) return Reject("source-instance");
        if (intent.Trigger == _parryStartTrigger || intent.Trigger.StartsWith("event:", StringComparison.Ordinal) &&
            (intent.Trigger[6..] == _switchInEvent || intent.Trigger[6..] == _switchOutEvent || intent.Trigger[6..] == _fallbackEvent))
            return Reject("switch-playback-is-world-controlled");

        int previousActive = ActiveRole;
        string quickAidAction = "";
        (float X, float Z, float Yaw) quickSpot = default;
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
            // 必须先寻位，再切换前台和消耗支援机会，避免失败时留下半次交接。
            if (quickAid && (_authority.NextRole(member.Role) is not int next ||
                _target?.Describe() is not { Hp: > 0 } target ||
                !TryTargetSide(member, _members[next], target, Parties ?? [this], out quickSpot)))
                return Reject("quick-aid-no-placement");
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
            // 普通切人可由 SwitchAuto 抢先退场。连携只保留攻击续段，不能让旧客户端启动普通切出。
            bool autoExit = member.ExitDeadline != 0 && intent.Trigger == "auto" &&
                _catalog.Action(member.Guid).Routes.Any(route => route.Text("routeKey") == intent.RouteKey &&
                    route.Field("trigger").Field("RequiredWindow").Text("Tag") == "SwitchAuto");
            if (autoExit && member.HideOnExit) return Reject("chain-exit-is-world-controlled");
            if (!_authority.TryAccept(member.Role, member.Guid, elapsed, intent, nowMs, out int entryUs,
                OnInputClock(intent.DecisionTimeUs, nowMs), RouteFailure, WorldTimeMs(tick)))
                return Reject("route-arbitration");

            if (intent.TargetGuid.Length > 0)
            {
                // 连续自动路由可以延续合轴，被受击等其他动作接管则终止。
                if (intent.Trigger is not ("auto" or "complete")) member.PendingAttackExit = false;
                BeginAction(member, intent.TargetGuid, entryUs, tick);
                if (autoExit) MarkExitPlaying(member, tick);
                else if (member.PendingAttackExit && member.Guid != _catalog.Root(member.Role))
                    ScheduleAttackExit(member, tick, nowMs);
            }
        }
        if (previousActive != ActiveRole)
        {
            var outgoing = _members[previousActive];
            var incoming = _members[ActiveRole];
            var defense = _authority.LastSwitchDefense;
            bool quickAid = quickAidAction.Length != 0;
            bool resume = defense == null && !quickAid && incoming.Visible && incoming.PendingAttackExit &&
                !incoming.PlayingExit && incoming.ExitDeadline > tick && !InSwitchWindow(incoming, tick, "SwitchExecute");
            _switchThreat = defense != null ? intent.SwitchThreat : null;
            incoming.PendingAttackExit = false;
            incoming.HideOnExit = false;
            incoming.ExitDeadline = 0;
            incoming.PlayingExit = false;
            _authority.FinishExit(incoming.Role, _switchOutEvent);
            _parry = null;
            if (defense != null || quickAid) Retire(outgoing, tick, nowMs);
            else
            {
                outgoing.ExitDelayUs = 0;
                outgoing.ExitDeadline = tick + (ulong)(2500 * 1000 / WorldSettings.StepUs);
                // 只有攻击已捕获切人、尚未到执行窗口时才允许原地切回。受击和闪避也可能延迟退场。
                outgoing.PendingAttackExit = !TryStartExit(outgoing, tick, nowMs) && DelaysAttackExit(outgoing, tick);
            }
            if (quickAid)
            {
                _switchOutcome = PartySwitchOutcome.QuickAid;
                Place(incoming, quickSpot.X, quickSpot.Z, quickSpot.Yaw, tick);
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
                if (!resume)
                {
                    var spot = SwitchPlacement(outgoing, incoming);
                    Place(incoming, spot.X, spot.Z, outgoing.Yaw, tick);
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

    private bool InSwitchWindow(Member member, ulong tick, string tag)
    {
        int phase = Phase(member, tick);
        foreach (var clip in _catalog.Action(member.Guid).Windows)
        {
            var window = clip.Field("data").Field("routewindow");
            if (window.Text("type") == "ExecuteRouteWindow" && window.Text("Tag") == tag &&
                phase >= clip.Number("startUs") - 2 && phase <= clip.Number("endUs") + 2) return true;
        }
        return false;
    }

    private bool DelaysAttackExit(Member member, ulong tick) =>
        _catalog.Action(member.Guid).Hits.Samples.Count != 0 &&
        InSwitchWindow(member, tick, "SwitchCapture") && !InSwitchWindow(member, tick, "SwitchExecute");

    private void ScheduleAttackExit(Member member, ulong tick, long nowMs)
    {
        // 动作正常到执行窗即切出。无执行窗的过渡段可自动衔接，按新实例时长续期。
        // 仅在客户端没有继续上报时按本段结束时间兜底，避免固定一秒截断攻击。
        int remaining = Math.Max(0, _catalog.DurationUs(member.Role, member.Guid) - Phase(member, tick));
        int steps = (remaining + SendToleranceUs + WorldSettings.StepUs - 1) / WorldSettings.StepUs;
        member.ExitDelayUs = 0;
        member.ExitDeadline = tick + (ulong)steps;
        _authority.AllowAttackExit(member.Role, _switchOutEvent, nowMs + steps * WorldSettings.StepUs / 1000,
            member.HideOnExit);
    }

    private bool TryStartExit(Member member, ulong tick, long nowMs)
    {
        if (member.PlayingExit || !TryStartSwitchAction(member, _switchOutEvent, tick, nowMs)) return false;
        MarkExitPlaying(member, tick);
        return true;
    }

    private void MarkExitPlaying(Member member, ulong tick)
    {
        member.PendingAttackExit = false;
        member.PlayingExit = true;
        int remaining = _catalog.DurationUs(member.Role, member.Guid) - member.EntryUs;
        ulong finish = tick + (ulong)((Math.Max(0, remaining) + WorldSettings.StepUs - 1) / WorldSettings.StepUs);
        member.ExitDeadline = Math.Min(member.ExitDeadline, finish);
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
        member.PendingAttackExit = false;
        member.HideOnExit = false;
        member.ExitDeadline = 0;
        member.PlayingExit = false;
        member.PendingLaunchReaction = "";
        member.QuickAidUntilTick = 0;
        member.Visible = false;
        ResetAction(member, tick, nowMs);
        _authority.FinishExit(member.Role, _switchOutEvent);
    }

    private void CapturePathOrigin(Member member, string clip)
    {
        if (member.PathOrigins.ContainsKey(clip)) return;
        long? target = _target != null && _target.Distance(member.X, member.Z, member.TargetLocked).HasValue
            ? _target.Describe().EntityId : null;
        member.PathOrigins.Add(clip, (new Vector2(member.X, member.Z), target));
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
        member.StartDelayUs = member.DelayUs;
        member.SkippedUs = 0;
        member.CurrentPhase = entryUs;
        member.ClipYaw.Clear();
        member.HitRounds.Clear();
        member.NextHit = 0;
        member.PathOrigins.Clear();
        var timeline = _catalog.Action(member.Guid).Hits;
        foreach (var (clip, start) in timeline.PathStarts)
            if (start == entryUs) CapturePathOrigin(member, clip);
        var samples = timeline.Samples;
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

    internal void RetimeThreat(long entity, ulong instance, string clip, ulong impact, ulong expires)
    {
        var update = _threats.Retime(entity, instance, clip, impact, expires);
        if (update == null) return;
        var state = Active;
        state.Threat = update;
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
            bool readyToExit = m.ExitDeadline != 0 && (!m.PendingAttackExit || InSwitchWindow(m, tick, "SwitchExecute"));
            if (m.ExitDeadline != 0 && (tick >= m.ExitDeadline || (m.HideOnExit && readyToExit)))
            {
                Retire(m, tick, nowMs);
                ActionChanged?.Invoke(Describe(m, _lastIntent));
                continue;
            }
            if (readyToExit && TryStartExit(m, tick, nowMs))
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
        // 立即命中和延迟结算都走这里。一次动作只广播一次，后续命中仍由无敌区间拦截。
        if (defense.Interception == PartyHitOutcome.PerfectEvade && role == ActiveRole &&
            member.LastPerfectEvade != member.Instance)
        {
            member.LastPerfectEvade = member.Instance;
            _authority.ConfirmPerfectEvade(role, WorldTimeMs(tick));
            ActionChanged?.Invoke(new WorldPartyActionState
            {
                EntityId = _entity, Role = role, ActiveRole = ActiveRole, Instance = member.Instance,
                Tick = tick, PerfectEvade = true
            });
        }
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
        StopOnContact(role, HitStopSpec.From(entry.Real("HitStopDuration"), entry.Real("HitStopScale")));
        return true;
    }

    private void ResolveHits(Member m, ulong tick, int phase)
    {
        if (_target == null) return;
        var action = _catalog.Action(m.Guid);
        var samples = action.Hits.Samples;
        foreach (var (clip, start) in action.Hits.PathStarts)
            if (start >= m.EntryUs && start <= phase && IsPoseFresh(m, tick))
                CapturePathOrigin(m, clip);
        bool changed = false;
        if (m.NextHit >= samples.Count || samples[m.NextHit].Time > phase) return;
        // 在世界线程顺序消费命中 Tick 可见的最后一份记录，晚到样本只影响后续 Tick。
        var pose = m.PoseHistory.Last();
        while (m.NextHit < samples.Count && samples[m.NextHit].Time <= phase)
        {
            var hit = samples[m.NextHit++];
            var target = _target.Describe();
            if (hit.StartsRound)
            {
                if (!hit.AllowEnemy || !IsPoseFresh(m, tick)) continue;
                m.ClipYaw.TryAdd(hit.Clip, pose.Yaw);
                if (hit.Limit > 0 && m.HitRounds.Count(r => r.Clip == hit.Clip && r.Round == hit.Round) >= hit.Limit) continue;
                if (hit.Scope.Field("shape").Number("shapeType") == PartyHitTimeline.TravelPath)
                {
                    if (!m.PathOrigins.TryGetValue(hit.Clip, out var origin) ||
                        !PartyCombatTarget.Crossed(target, origin.Position, new(pose.X, pose.Z), hit, origin.Target == target.EntityId)) continue;
                }
                else if (!_target.Overlaps(pose.X, pose.Z, pose.Yaw, m.ClipYaw[hit.Clip], hit)) continue;
                m.HitRounds.Add((hit.Clip, hit.Round, target.EntityId));
            }
            else if (!m.HitRounds.Contains((hit.Clip, hit.Round, target.EntityId))) continue;
            if (hit.DetectionOnly || hit.EffectId == 0) continue;
            var direction = PartyDefense.TowardsHitSource(pose.X, pose.Z, pose.Yaw, m.ClipYaw[hit.Clip], target.X, target.Z, hit);
            int offset = Math.Clamp(WorldSettings.StepUs - phase + hit.Time, 0, WorldSettings.StepUs);
            if (Chains != null)
            {
                Chains.Queue(this, m.Role, m.Instance, m.Guid, hit, offset, direction);
                continue;
            }
            ApplyStrike(m.Role, m.Instance, action.Data.Number("id"), hit, tick, offset, direction);
            changed = true;
        }
        if (changed) PublishResources(m.Role);
    }

    internal void ApplyStrike(int role, ulong instance, int action, PartyHitTimeline.Sample hit,
        ulong tick, int offset, Vector2 direction)
    {
        if (_target!.Apply(_entity, role, instance, action, hit, tick, offset, _authority, direction))
            StopOnContact(role, hit.Stop);
    }

    internal void PublishResources(int role) => ResourcesChanged?.Invoke(Describe(_members[role], _lastIntent));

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

    // 连携以目标为圆心，从原前台所在侧交替向两边找空位。普通切人与招架不走此策略。
    // 连携使用开窗绑定的目标，快速支援使用当前战斗目标。两者都由世界一次选定落点及朝向。
    private bool TryTargetSide(Member outgoing, Member incoming, WorldCombatTarget target,
        IEnumerable<WorldPartyActor> parties, out (float X, float Z, float Yaw) spot)
    {
        spot = default;
        var bounds = _catalog.Bounds;
        var config = _catalog.Data.Field("assistEntry");
        float Radius(Member m) => (float)_catalog.Definition(m.Role).Data.Real("characterRadius", .5);
        float radius = Radius(incoming);
        double gap = radius + config.Real("clearance");
        double distance = Math.Max(config.Real("radius"), target.Radius + gap);
        float dx = target.X - outgoing.X, dz = target.Z - outgoing.Z;
        double heading = dx * dx + dz * dz < .0001f ? outgoing.Yaw * Math.PI / 180 : Math.Atan2(dx, dz);
        var others = parties.SelectMany(p => p._members.Values).Where(m => m.Visible && m != incoming).ToArray();
        foreach (var candidate in config.Items("angles"))
        {
            double angle = candidate.GetDouble() * Math.PI / 180;
            if (Math.Abs(distance * Math.Sin(angle)) < gap) continue;
            // 朝向目标时正角为右侧。跳过原射线及过窄的横向偏移。
            var (sin, cos) = Math.SinCos(heading - angle);
            float x = target.X - (float)(distance * sin), z = target.Z - (float)(distance * cos);
            if (x < bounds.MinX + radius || x > bounds.MaxX - radius ||
                z < bounds.MinZ + radius || z > bounds.MaxZ - radius) continue;
            if (others.Any(m => double.Hypot(x - m.X, z - m.Z) < gap + Radius(m))) continue;
            spot = (x, z, MathF.Atan2(target.X - x, target.Z - z) * (180f / MathF.PI));
            return true;
        }
        return false;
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
        long t = (long)(tick - member.StartedTick) * WorldSettings.StepUs + member.EntryUs + member.SkippedUs
            - (member.DelayUs - member.StartDelayUs);
        int d = _catalog.DurationUs(member.Role, member.Guid);
        return d > 0 && _catalog.Loop(member.Role, member.Guid) ? (int)(t % d) : (int)Math.Min(t, d);
    }

    private WorldPose Pose(Member member) => new() { EntityId = _entity, X = member.X, Z = member.Z,
        YawDegrees = member.Yaw, PartyInstance = member.Instance, PartyRole = member.Role,
        LastProcessedInput = member.LastPose, PartyPhaseUs = member.CurrentPhase,
        PlacementGeneration = member.Placement.Generation, PartySkippedUs = member.SkippedUs, PartyDelayUs = member.DelayUs };

    private WorldPartyActionState Describe(Member m, uint seq = 0, bool rejected = false)
    {
        var state = new WorldPartyActionState
        {
            EntityId = _entity, Role = m.Role, ActionGuid = m.Guid, Instance = m.Instance,
            Tick = m.StartedTick, ActionStartDelayUs = m.StartDelayUs, EntryUs = m.EntryUs, ActiveRole = ActiveRole, Visible = m.Visible,
            Sequence = seq, Rejected = rejected, Pose = Pose(m), Placement = m.Placement, SkippedUs = m.SkippedUs,
            ExitPlaying = m.PlayingExit,
            SwitchOutcome = m.HideOnExit ? PartySwitchOutcome.ChainAttack : PartySwitchOutcome.None,
            QuickAidUntilTick = QuickAidUntil(m)
        };
        _authority.WriteEvadeState(m.Role, state);
        foreach (var (attribute, amount) in _authority.Resources(m.Role)) state.Resources.Add(attribute, amount);
        return state;
    }
}
