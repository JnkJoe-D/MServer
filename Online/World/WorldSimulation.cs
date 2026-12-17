using Game.Online.Protocol;

namespace MServer.Online;

/// <summary>只在世界循环拥有的线程上下文访问，统一分配实体 ID 和推进位姿。</summary>
internal sealed class WorldSimulation(WorldMapCatalog? actionCatalog = null, PartyActionCatalog? partyCatalog = null,
    double playerMaxSpeed = WorldSettings.PlayerMaxSpeed)
{
    private const float StepDistance = WorldSettings.MoveSpeed / WorldSettings.TickRate;
    private readonly Dictionary<int, Actor> _actors = new();
    private readonly WorldCombatTargetState? _combat = actionCatalog?.Target is { } target ? new(target) : null;
    private readonly PartyCombatTarget? _partyTarget = PartyCombatTarget.Create(partyCatalog);
    private long _nextEntityId;
    private WorldEnemy? _enemy;
    private WorldChainAttack? _chains;
    private long? _disconnectedChainPlayer;
    internal PartyChainWindow? ChainWindow => _chains?.Window;
    internal long EnemyStunRemainingUs => _enemy?.StunRemainingUs ?? 0;
    internal event Action<PartyChainWindow, ChainOutcome, int>? ChainChanged;

    // 网络层只能传入当前连接，不接受报文声明的所有者、角色动作 GUID 或世界时间。
    internal ChainOutcome ChooseChain(int peer, ulong id, long target, int? role, long nowMs)
    {
        if (_chains == null || FindActor(peer)?.Party is not { } party) return ChainOutcome.Rejected;
        return _chains.Choose(party, id, target, role, Tick, nowMs,
            _actors.Values.Select(actor => actor.Party!).Where(p => p != null));
    }

    private IPartyCombatTarget? PartyTarget => _enemy ?? (IPartyCombatTarget?)_partyTarget;
    public event Action<WorldActorInfo>? EnemyJoined;
    public event Action<long>? EnemyLeft;
    public event Action<WorldPartyActionState>? EnemyAction;

    private void PrepareEnemy()
    {
        if (_enemy != null || partyCatalog == null || partyCatalog.Enemy.ValueKind != System.Text.Json.JsonValueKind.Object) return;
        _enemy = new WorldEnemy(partyCatalog, () => ++_nextEntityId, Tick);
        if (partyCatalog.HasChainActions)
        {
            _chains = new WorldChainAttack(partyCatalog, _enemy);
            _chains.Changed += (window, outcome, role) =>
            {
                _disconnectedChainPlayer = null;
                _enemy.UpdateChainClock(ChainWindow, window.EnemyEntity);
                ChainChanged?.Invoke(window, outcome, role);
            };
        }
        _enemy.Spawned += info => EnemyJoined?.Invoke(info);
        _enemy.Removed += id => EnemyLeft?.Invoke(id);
        _enemy.Changed += state => EnemyAction?.Invoke(state);
        _enemy.Hit += hit => PartyHit?.Invoke(hit);
    }

    internal IEnumerable<WorldActorInfo> DescribeEnemies()
    {
        if (_enemy?.Alive == true) yield return _enemy.DescribeActor();
    }

    internal sealed class Actor(long entityId, ControlSessions.Admission admission)
    {
        public long EntityId { get; } = entityId;
        public ControlSessions.Admission Admission { get; } = admission;
        public float X { get; set; }
        public float Z { get; set; }
        public float Yaw { get; set; }
        public float MoveX { get; set; }
        public float MoveZ { get; set; }
        public uint InputSequence { get; set; }
        public uint ProcessedInput { get; set; }
        public long InputAtMs { get; set; }
        public long NextActionAtMs { get; set; }
        public WorldActionActor? Action { get; init; }
        public WorldPartyActor? Party { get; init; }
        internal ulong SettledStrikeInstance { get; set; }
        internal int SettledStrikeSample { get; set; }
    }

    public ulong Tick { get; private set; }
    public int Count => _actors.Count;
    public event Action<WorldCombatHit>? CombatHit;
    public event Action<WorldCombatHit>? PartyHit;
    public IEnumerable<KeyValuePair<int, Actor>> Actors => _actors;

    public Actor Spawn(int peer, ControlSessions.Admission admission)
    {
        var role = actionCatalog?.Find(admission.CharacterDefinitionId);
        if (actionCatalog != null && role == null)
            throw new InvalidOperationException($"动作试点未配置角色 {admission.CharacterDefinitionId}。");

        if (_actors.Count == 0 && _partyTarget != null)
        {
            _partyTarget.Hit -= ForwardPartyHit;
            _partyTarget.Hit += ForwardPartyHit;
        }
        var id = ++_nextEntityId;
        PrepareEnemy();
        var spawnX = ((id - 1) % WorldSettings.PlayerLimit - 3.5f) * 2f;
        var actor = new Actor(id, admission)
        {
            X = spawnX,
            Party = partyCatalog == null ? null : new WorldPartyActor(id, admission.CharacterDefinitionId,
                admission.PartyLevels ?? throw new InvalidOperationException("队伍入场缺少角色等级。"),
                partyCatalog, Tick, spawnX, PartyTarget, playerMaxSpeed)
            {
                Chains = _chains,
                // 延迟枚举，快速支援提交时读取在场队员，包含后来加入的队伍。
                Parties = _actors.Values.Select(a => a.Party).OfType<WorldPartyActor>()
            },
            Action = role == null ? null : new WorldActionActor(role, new WorldActionPose(spawnX, 0, 0), Tick, _combat)
        };
        if (_combat != null && actor.Action is { } action)
            action.StrikeSampled += sample => ResolveStrike(actor, sample);
        if (_enemy != null && actor.Party is { } party)
            party.Parried += (source, effect) => _enemy.Counter(source, effect, party);
        _actors.Add(peer, actor);
        if (_disconnectedChainPlayer == admission.PlayerId && actor.Party != null)
        {
            _chains?.Rejoin(actor.Party, Tick);
            if (ChainWindow?.OwnerEntity == actor.EntityId) _disconnectedChainPlayer = null;
        }
        return actor;
    }

    public Actor? FindActor(int peer) => _actors.GetValueOrDefault(peer);

    public bool Contains(int peer) => _actors.ContainsKey(peer);
    public bool TryRemove(int peer, out Actor? actor)
    {
        if (!_actors.Remove(peer, out actor)) return false;
        if (actor.Party != null) _enemy?.Forget(actor.Party);
        if (ChainWindow?.OwnerEntity == actor.EntityId)
            _disconnectedChainPlayer = actor.Admission.PlayerId;
        // 最后一人离场即结束本轮战斗。下轮首次进入时统一走 PrepareEnemy 和正常出生流程。
        if (_actors.Count == 0)
        {
            _disconnectedChainPlayer = null;
            _chains = null;
            _enemy = null;
        }
        return true;
    }

    private void ForwardPartyHit(WorldCombatHit hit) => PartyHit?.Invoke(hit);

    public void Submit(int peer, WorldMoveInput message, long nowMs)
    {
        if (!_actors.TryGetValue(peer, out var actor) ||
            (actor.Action != null || actor.Party != null) ||
            message.InputSequence <= actor.InputSequence ||
            !float.IsFinite(message.MoveX) || !float.IsFinite(message.MoveZ))
            return;

        var x = Math.Clamp(message.MoveX, -1f, 1f);
        var z = Math.Clamp(message.MoveZ, -1f, 1f);
        var length = MathF.Max(1f, MathF.Sqrt(x * x + z * z));
        actor.MoveX = x / length;
        actor.MoveZ = z / length;
        actor.InputSequence = message.InputSequence;
        actor.InputAtMs = nowMs;
    }

    public void SubmitActionMove(int peer, WorldMoveIntent intent, long nowMs)
    {
        if (_actors.TryGetValue(peer, out var actor))
            actor.Action?.Submit(intent, nowMs);
    }

    public void SubmitStrike(int peer, WorldStrikeInput input, long nowMs)
    {
        if (_actors.TryGetValue(peer, out var actor))
            actor.Action?.SubmitAttack(input.InputSequence, input.SourceActionInstance, nowMs);
    }

    public void SubmitEvade(int peer, WorldEvadeInput input, long nowMs)
    {
        if (_actors.TryGetValue(peer, out var actor))
            actor.Action?.SubmitEvade(input.InputSequence, input.Pressed, input.StartsAction, nowMs);
    }

    public WorldCombatTarget? DescribeCombatTarget() => PartyTarget?.Describe() ?? _combat?.Describe();

    private void ResolveStrike(Actor actor, WorldStrikeSample sample)
    {
        if (sample.Action.Instance < actor.SettledStrikeInstance ||
            (sample.Action.Instance == actor.SettledStrikeInstance && sample.SampleIndex <= actor.SettledStrikeSample))
            return;
        actor.SettledStrikeInstance = sample.Action.Instance;
        actor.SettledStrikeSample = sample.SampleIndex;
        var hit = _combat?.TryResolve(actor.EntityId, sample);
        if (hit != null) CombatHit?.Invoke(hit);
    }

    public WorldActorAction? AcceptAction(int peer, int actionId, long nowMs)
    {
        if (!_actors.TryGetValue(peer, out var actor) || actor.Action != null || actor.Party != null || nowMs < actor.NextActionAtMs ||
            !WorldSettings.ActionRelayMinimumIntervalMs.TryGetValue(
                (actor.Admission.CharacterDefinitionId, actionId), out var intervalMs))
            return null;

        actor.NextActionAtMs = nowMs + intervalMs;
        return new WorldActorAction { EntityId = actor.EntityId, ActionId = actionId };
    }

    public void Step(long nowMs)
    {
        Tick++;
        // 敌人预警、受击快照和后续动作使用同一资源时点。
        foreach (var actor in _actors.Values) actor.Party?.AdvanceResources(Tick);
        // 截止 tick 先结算最后一段慢放，随后关闭窗口。与怪物共享同一世界时段。
        foreach (var actor in _actors.Values)
            actor.Party?.AdvanceActionClocks(ChainWindow, Tick);
        if (_enemy != null && _actors.Count > 0)
            _enemy.Step(Tick, nowMs, _actors.Values.Select(a => a.Party!).ToArray(), ChainWindow);
        _chains?.Expire(Tick);
        foreach (var actor in _actors.Values)
        {
            if (actor.Party != null)
            {
                actor.Party.Step(Tick, nowMs);
                continue;
            }
            if (actor.Action is { } action)
            {
                action.Step(Tick, nowMs);
                var pose = action.Pose;
                actor.X = (float)pose.X;
                actor.Z = (float)pose.Z;
                actor.Yaw = (float)pose.Yaw;
                continue;
            }

            actor.ProcessedInput = actor.InputSequence;
            if (nowMs - actor.InputAtMs >= WorldSettings.InputLifetimeMs || (actor.MoveX == 0 && actor.MoveZ == 0))
                continue;

            var edge = WorldSettings.ArenaHalfSize;
            actor.X = Math.Clamp(actor.X + actor.MoveX * StepDistance, -edge, edge);
            actor.Z = Math.Clamp(actor.Z + actor.MoveZ * StepDistance, -edge, edge);
            actor.Yaw = MathF.Atan2(actor.MoveX, actor.MoveZ) * (180f / MathF.PI);
        }
        _chains?.Settle(Tick);
    }

    public WorldSnapshot Snapshot()
    {
        var snapshot = new WorldSnapshot { Tick = Tick };
        if (_enemy?.Alive == true) snapshot.Actors.Add(_enemy.Pose());
        foreach (var actor in _actors.Values)
        {
            if (actor.Party is { } party)
            {
                snapshot.Actors.AddRange(party.VisiblePoses);
                continue;
            }
            var pose = Pose(actor);
            if (actor.Action is { } action)
            {
                var frame = action.Checkpoint;
                pose.Movement = new WorldMoveCheckpoint
                {
                    Action = DescribeAction(frame.Action, Tick, WorldSettings.StepUs),
                    ElapsedUs = frame.ElapsedUs,
                    FromActionId = frame.FromActionId,
                    SourcePhaseUs = frame.SourcePhaseUs,
                    Generation = frame.Generation,
                    SampleSequence = frame.SampleSequence,
                    Pressed = frame.Pressed,
                    MoveX = frame.MoveX,
                    MoveZ = frame.MoveZ,
                    LastStrikeSequence = action.LastAttackSequence,
                    LastEvadeSequence = action.LastEvadeSequence,
                    EvadePressed = frame.EvadePressed,
                    SmoothedMagnitude = frame.SmoothedMagnitude,
                    SmoothVelocity = frame.SmoothVelocity,
                    RawX = frame.Raw.X,
                    RawZ = frame.Raw.Y,
                    ResidualX = frame.Residual.X,
                    ResidualZ = frame.Residual.Y,
                    ResidualVelocityX = frame.ResidualVelocity.X,
                    ResidualVelocityZ = frame.ResidualVelocity.Y
                };
            }
            snapshot.Actors.Add(pose);
        }
        return snapshot;
    }

    public WorldActorInfo Describe(Actor actor)
    {
        var info = new WorldActorInfo
        {
            PlayerId = actor.Admission.PlayerId,
            CharacterDefinitionId = actor.Party?.ActiveRole ?? actor.Admission.CharacterDefinitionId,
            Pose = actor.Party?.Active.Pose ?? Pose(actor),
            PartyAction = actor.Party?.Active,
            CurrentAction = actor.Action is { } action ? DescribeAction(action.State, Tick, WorldSettings.StepUs) : null
        };
        if (actor.Party != null) info.PartyMembers.AddRange(actor.Party.Members);
        return info;
    }

    internal static WorldActionInstance DescribeAction(WorldActionState state, ulong observedTick, int observedOffsetUs) =>
        new()
        {
            Instance = state.Instance,
            ActionId = state.ActionId,
            StartedTick = state.StartedTick,
            StartOffsetUs = state.StartOffsetUs,
            EntryUs = state.EntryUs,
            PhaseUs = state.PhaseUs,
            ObservedTick = observedTick,
            ObservedOffsetUs = observedOffsetUs
        };

    private static WorldPose Pose(Actor actor) => new()
    {
        EntityId = actor.EntityId, X = actor.X, Z = actor.Z,
        YawDegrees = actor.Yaw, LastProcessedInput = actor.ProcessedInput
    };
}
