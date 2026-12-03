namespace MServer.Online;

/// <summary>拥有权威输入队列、输入超时与攻击采样。运动由两端共用的推进器计算。</summary>
internal sealed class WorldActionActor
{
    private readonly WorldActionMotor _motor;
    private readonly IReadOnlyDictionary<int, WorldCombatAttackSpec> _attacks;
    private readonly bool _requiresAttackInstance;
    private readonly WorldCombatTargetState? _combatTarget;
    private readonly bool _supportsEvade;
    private readonly Queue<(WorldMoveIntent? Move, WorldActionTrigger Trigger, uint Sequence, bool Pressed, bool StartsAction, ulong SourceActionInstance, long ArrivalMs)> _inputs = new();
    private uint _lastAttackSequence;
    private uint _lastEvadeSequence;
    private long _lastInputAtMs;

    public WorldActionActor(WorldActionCatalog catalog, WorldActionPose spawn, ulong tick, WorldCombatTargetState? combatTarget = null)
    {
        _attacks = catalog.Attacks;
        _requiresAttackInstance = catalog.RequiresAttackInstance;
        _supportsEvade = catalog.SupportsEvade;
        _combatTarget = combatTarget;
        var initialAction = new WorldActionState(1, catalog.Root.ActionId, tick, WorldSettings.StepUs, 0, 0);
        var seed = new WorldMotionCheckpoint(spawn, initialAction, 0, 0, 0, 0, 0, false, 0, 0);
        _motor = new WorldActionMotor(catalog.Definitions, catalog.ShortMoveThresholdUs, WorldSettings.ArenaHalfSize,
            seed, AimYaw, catalog.MoveDecelerationSeconds,
            catalog.ResidualDurationSeconds);
        _motor.ActionStarted += state => ActionStarted?.Invoke(state);
        if (_attacks.Count != 0) _motor.HitSampled += OnHitSampled;
    }

    public WorldActionPose Pose => _motor.Pose;
    public WorldActionState State => _motor.State;
    public WorldMotionCheckpoint Checkpoint => _motor.Capture();
    public uint LastAttackSequence => _lastAttackSequence;
    public uint LastEvadeSequence => _lastEvadeSequence;
    public bool HasPerfectEvade => _motor.HasPerfectEvade;
    public event Action<WorldActionState>? ActionStarted;
    public event Action<WorldStrikeSample>? StrikeSampled;

    public void Submit(WorldMoveIntent input, long arrivalMs)
    {
        if (input.Generation != 0 && float.IsFinite(input.X) && float.IsFinite(input.Z) &&
            float.IsFinite(input.Raw.X) && float.IsFinite(input.Raw.Y))
            _inputs.Enqueue((input, default, 0, false, false, 0, arrivalMs));
    }

    public void SubmitAttack(uint sequence, ulong sourceActionInstance, long arrivalMs)
    {
        if (_attacks.Count != 0 && sequence != 0)
            _inputs.Enqueue((null, WorldActionTrigger.LightAttackStarted, sequence, true, true, sourceActionInstance, arrivalMs));
    }

    public void SubmitEvade(uint sequence, bool pressed, bool startsAction, long arrivalMs)
    {
        if (_supportsEvade && sequence != 0)
            _inputs.Enqueue((null, WorldActionTrigger.EvadeStarted, sequence, pressed, startsAction, 0, arrivalMs));
    }

    public void Step(ulong tick, long nowMs)
    {
        while (_inputs.TryDequeue(out var next))
        {
            ExpireInput(tick, next.ArrivalMs);
            if (next.Move is { } input)
            {
                if (_motor.ApplyMove(input, tick)) _lastInputAtMs = next.ArrivalMs;
            }
            else
            {
                ref uint confirmed = ref (next.Trigger == WorldActionTrigger.EvadeStarted
                    ? ref _lastEvadeSequence : ref _lastAttackSequence);
                if (next.Sequence <= confirmed) continue;
                // 窗口拒绝也确认该序号，迟到的重复输入无法在之后起招。
                confirmed = next.Sequence;
                if (next.Trigger == WorldActionTrigger.EvadeStarted)
                    _motor.ApplyEvade(next.Pressed, next.Pressed && next.StartsAction, tick);
                else if (MatchesAttackSource(next.SourceActionInstance))
                    _motor.Trigger(next.Trigger, tick);
            }
        }
        ExpireInput(tick, nowMs);
        _motor.Step(tick);
    }

    private bool MatchesAttackSource(ulong sourceInstance)
    {
        if (!_requiresAttackInstance) return true;
        var current = State;
        return sourceInstance == 0 ? !_attacks.ContainsKey(current.ActionId) : sourceInstance == current.Instance;
    }

    private void OnHitSampled(int index, ulong tick, int offsetUs)
    {
        var action = State;
        StrikeSampled?.Invoke(new WorldStrikeSample(action, Pose, _attacks[action.ActionId].Hits[index], index, tick, offsetUs));
    }

    private void ExpireInput(ulong tick, long nowMs)
    {
        if (_motor.Pressed && nowMs - _lastInputAtMs >= WorldSettings.InputLifetimeMs) _motor.Release(tick);
    }

    private double? AimYaw(WorldActionPose pose) =>
        _combatTarget != null && _combatTarget.TryAim(pose, out double x, out double z)
            ? Math.Atan2(x, z) * (180 / Math.PI) : null;
}