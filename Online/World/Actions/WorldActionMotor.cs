#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Game.Online.Motion
{
    /// <summary>按发布动作数据推进位姿。调用者提供 Tick、输入和可选的动作采样点。</summary>
    internal sealed class WorldActionMotor
    {
        public const int SampleRate = 60;
        public const int TickRate = 20;
        public const int StepUs = 1_000_000 / TickRate;
        private const int MicrosecondsPerSecond = 1_000_000;
        private const float RawMoveThresholdSquared = 0.01f;
        private const float LostMoveThresholdSquared = 0.001f;

        private readonly IReadOnlyDictionary<int, WorldActionDefinition> _actions;
        private readonly int _shortMoveThresholdUs;
        private readonly double _boundary;
        private readonly float _moveDecelerationSeconds;
        private readonly float _residualDurationSeconds;
        private readonly Func<WorldActionPose, double?>? _resolveCombatAim;
        private (WorldActionRoute Route, int ExitUs)? _bufferedAttack;
        private WorldActionDefinition _action = null!;
        private WorldActionMotion _motion = null!;
        private WorldActionTransition? _completion;
        private WorldActionState _state;
        private int _fromActionId;
        private double _sourcePhaseUs;
        private long _elapsedUs;
        private uint _generation;
        private uint _sampleSequence;
        private double _moveX;
        private double _moveZ;
        private float _smoothedMagnitude;
        private float _smoothVelocity;
        private Vector2 _raw;
        private Vector2 _residual;
        private Vector2 _residualVelocity;

        public WorldActionMotor(IReadOnlyDictionary<int, WorldActionDefinition> actions, int shortMoveThresholdUs,
            double boundary, WorldMotionCheckpoint initial, Func<WorldActionPose, double?>? resolveCombatAim = null,
            float moveDecelerationSeconds = 0f,
            float residualDurationSeconds = 0f)
        {
            _actions = actions;
            _shortMoveThresholdUs = shortMoveThresholdUs;
            _boundary = boundary;
            _moveDecelerationSeconds = moveDecelerationSeconds;
            _residualDurationSeconds = residualDurationSeconds;
            _resolveCombatAim = resolveCombatAim;
            Restore(initial);
        }

        public WorldActionPose Pose { get; private set; }
        public bool Pressed { get; private set; }
        private bool EvadePressed { get; set; }
        public bool HasPerfectEvade
        {
            get
            {
                int phase = PhaseUs;
                foreach (var window in _action.PerfectEvadeWindows)
                    if (window.Contains(phase)) return true;
                return false;
            }
        }
        public WorldActionState State => new(_state.Instance, _state.ActionId, _state.StartedTick,
            _state.StartOffsetUs, _state.EntryUs, PhaseUs);
        public WorldMotionCheckpoint Capture() => new(Pose, State, _elapsedUs, _fromActionId, _sourcePhaseUs,
            _generation, _sampleSequence, Pressed, _moveX, _moveZ, _smoothedMagnitude, _smoothVelocity, EvadePressed,
            _raw, _residual, _residualVelocity);

        public event Action<WorldActionState>? ActionStarted;
        public event Action<int, ulong, int>? HitSampled;

        private int PhaseUs => _action.Loop
            ? (int)((_state.EntryUs + _elapsedUs) % _action.DurationUs)
            : (int)(_state.EntryUs + _elapsedUs);

        private int EndUs => _completion is { CompletionExitUs: > 0 } ? _completion.CompletionExitUs : _action.DurationUs;

        public void Restore(WorldMotionCheckpoint frame)
        {
            Pose = frame.Pose;
            Pressed = frame.Pressed;
            EvadePressed = frame.EvadePressed;
            _generation = frame.Generation;
            _sampleSequence = frame.SampleSequence;
            _moveX = frame.MoveX;
            _moveZ = frame.MoveZ;
            _smoothedMagnitude = frame.SmoothedMagnitude;
            _smoothVelocity = frame.SmoothVelocity;
            _raw = frame.Raw;
            _residual = frame.Residual;
            _residualVelocity = frame.ResidualVelocity;
            _state = frame.Action;
            _elapsedUs = frame.ElapsedUs;
            _fromActionId = frame.FromActionId;
            _sourcePhaseUs = frame.SourcePhaseUs;
            var edge = _fromActionId == 0 ? null : _actions[_fromActionId].TransitionTo(_state.ActionId);
            SetAction(_state.ActionId, edge, _sourcePhaseUs);
        }

        public bool ApplyMove(WorldMoveIntent input, ulong tick, int offsetUs = 0)
        {
            if (input.Kind == WorldMoveIntentKind.Direction)
            {
                if (!Pressed || input.Generation != _generation || input.SampleSequence <= _sampleSequence) return false;
                _sampleSequence = input.SampleSequence;
                SetDirection(input);
                return true;
            }

            if (input.Kind is WorldMoveIntentKind.Performed or WorldMoveIntentKind.Held)
            {
                if (!Pressed || input.Generation != _generation) return false;
                SetDirection(input);
                Route(input.Kind == WorldMoveIntentKind.Held ? WorldActionTrigger.MoveHoldPerformed :
                    WorldActionTrigger.MovePerformed, tick, offsetUs);
                return true;
            }

            // 可靠边沿逐个推进代次，连续方向样本只更新当前已按下的代次。
            if (input.Generation != _generation + 1) return false;
            switch (input.Kind)
            {
                case WorldMoveIntentKind.Start when !Pressed:
                    _generation = input.Generation;
                    _sampleSequence = 0;
                    Pressed = true;
                    SetDirection(input);
                    Route(WorldActionTrigger.MoveStarted, tick, offsetUs);
                    return true;
                case WorldMoveIntentKind.Release:
                    _generation = input.Generation;
                    _sampleSequence = 0;
                    Release(tick, offsetUs);
                    return true;
                default:
                    return false;
            }
        }

        public void Release(ulong tick, int offsetUs = 0)
        {
            if (!Pressed) return;
            Pressed = false;
            _moveX = _moveZ = 0;
            _raw = Vector2.Zero;
            Route(WorldActionTrigger.LostRawMove, tick, offsetUs);
        }

        public void Trigger(WorldActionTrigger trigger, ulong tick) => Route(trigger, tick, 0);

        public void ApplyEvade(bool pressed, bool startsAction, ulong tick, int offsetUs = 0)
        {
            EvadePressed = pressed;
            if (startsAction) Route(WorldActionTrigger.EvadeStarted, tick, offsetUs);
        }

        public void Step(ulong tick) => Advance(tick, 0, StepUs);

        // 本机可在世界 Tick 内采样。阻尼仍只在原 60 Hz 边界结算。
        public void Advance(ulong tick, int offsetUs, int untilUs)
        {
            int startUs = 0;
            for (int substep = 1; substep <= SampleRate / TickRate && offsetUs < untilUs; substep++)
            {
                int boundaryUs = (substep * MicrosecondsPerSecond + SampleRate / 2) / SampleRate;
                if (offsetUs >= boundaryUs)
                {
                    startUs = boundaryUs;
                    continue;
                }
                int endUs = Math.Min(boundaryUs, untilUs);
                while (offsetUs < endUs)
                {
                    RouteContinuous(tick, offsetUs);
                    if (_completion != null && PhaseUs == EndUs)
                    {
                        Start(_completion, tick, offsetUs);
                        RouteContinuous(tick, offsetUs);
                    }

                    int phaseUs = PhaseUs;
                    int advanceUs = Math.Min(endUs - offsetUs, EndUs - phaseUs);
                    if (phaseUs < _action.FilterEndUs)
                        advanceUs = Math.Min(advanceUs, _action.FilterEndUs - phaseUs);
                    if (_action.TurnWithMoveDirection)
                    {
                        int turnBoundary = phaseUs < _action.TurnStartUs ? _action.TurnStartUs : _action.ContinuousTurnEndUs;
                        if (phaseUs < turnBoundary) advanceUs = Math.Min(advanceUs, turnBoundary - phaseUs);
                    }
                    foreach (var window in _action.Windows)
                        if ((Pressed || window.Automatic) && phaseUs < window.StartUs)
                            advanceUs = Math.Min(advanceUs, window.StartUs - phaseUs);

                    var combat = _action.CombatTiming;
                    int aimUntilUs = combat?.AimUntilUs ?? 0;
                    bool aiming = phaseUs < aimUntilUs;
                    if (aiming) advanceUs = Math.Min(advanceUs, aimUntilUs - phaseUs);

                    int hitIndex = -1, hitUs = 0;
                    if (combat is { } timing)
                    {
                        for (int i = 0; i < timing.SamplesUs.Length; i++)
                        {
                            if (timing.SamplesUs[i] <= phaseUs) continue;
                            hitIndex = i;
                            hitUs = timing.SamplesUs[i];
                            advanceUs = Math.Min(advanceUs, hitUs - phaseUs);
                            break;
                        }
                    }
                    if (_bufferedAttack is { } buffered)
                        advanceUs = Math.Min(advanceUs, buffered.ExitUs - phaseUs);

                    if (advanceUs == 0) break;
                    AdvanceMotion(phaseUs, advanceUs, aiming);
                    offsetUs += advanceUs;
                    if (hitIndex >= 0 && PhaseUs == hitUs)
                        HitSampled?.Invoke(hitIndex, tick, offsetUs);
                    if (_bufferedAttack is { } ready && PhaseUs == ready.ExitUs)
                        Start(_action.TransitionTo(ready.Route.TargetActionId), tick, offsetUs);
                }
                offsetUs = endUs;
                if (offsetUs == boundaryUs)
                {
                    int stepUs = boundaryUs - startUs;
                    TickResidual(stepUs);
                    TickMoveFalloff(tick, offsetUs, stepUs);
                }
                startUs = boundaryUs;
            }
            // 恰好走到完成点时，下一步先消费输入再完成过渡。
        }

        private void SetDirection(WorldMoveIntent input)
        {
            double x = Math.Clamp(input.X, -1f, 1f), z = Math.Clamp(input.Z, -1f, 1f);
            double magnitudeSquared = x * x + z * z;
            double magnitude = Math.Sqrt(magnitudeSquared);
            double scale = Math.Max(1, magnitude);
            _moveX = x / scale;
            _moveZ = z / scale;
            _raw = Vector2.Clamp(input.Raw, -Vector2.One, Vector2.One);
            if (magnitudeSquared > RawMoveThresholdSquared)
            {
                _smoothedMagnitude = (float)magnitude;
                _smoothVelocity = 0f;
            }
        }

        private void TickResidual(int dtUs)
        {
            if (_residualDurationSeconds <= 0f)
            {
                _residual = _raw;
                _residualVelocity = Vector2.Zero;
                return;
            }

            // 与业务 MovementInput 的向量 SmoothDamp 一致，保留两个轴的方向和速度。
            float dt = dtUs / (float)MicrosecondsPerSecond;
            float frequency = 2f / Math.Max(0.0001f, _residualDurationSeconds);
            float t = frequency * dt;
            float attenuation = 1f / (1f + t * (1f + t * (0.48f + 0.235f * t)));
            var change = _residual - _raw;
            var step = (_residualVelocity + frequency * change) * dt;
            var next = _raw + (change + step) * attenuation;
            _residualVelocity = (_residualVelocity - frequency * step) * attenuation;
            if (Vector2.Dot(_raw - _residual, next - _raw) > 0f)
            {
                next = _raw;
                _residualVelocity = Vector2.Zero;
            }
            if (next.LengthSquared() < 0.0001f && _raw.LengthSquared() <= RawMoveThresholdSquared)
            {
                next = Vector2.Zero;
                _residualVelocity = Vector2.Zero;
            }
            _residual = next;
        }

        private void TickMoveFalloff(ulong tick, int offsetUs, int dtUs)
        {
            if (_moveX * _moveX + _moveZ * _moveZ > RawMoveThresholdSquared ||
                _smoothedMagnitude * _smoothedMagnitude <= LostMoveThresholdSquared)
                return;

            if (_moveDecelerationSeconds > 0f)
            {
                // 移动失效后速度沿最后方向衰减，归零判定只需要模长。
                // 按与 Unity SmoothDamp 相同的阻尼步计算，独立于时间轴内的分段点。
                float dt = dtUs / (float)MicrosecondsPerSecond;
                float frequency = 2f / Math.Max(0.0001f, _moveDecelerationSeconds);
                float timeRatio = frequency * dt;
                float attenuation = 1f / (1f + timeRatio * (1f + timeRatio * (0.48f + 0.235f * timeRatio)));
                float displacement = dt * (_smoothVelocity + frequency * _smoothedMagnitude);
                _smoothVelocity = attenuation * (_smoothVelocity - frequency * displacement);
                _smoothedMagnitude = Math.Max(0f, attenuation * (_smoothedMagnitude + displacement));
                if (_smoothedMagnitude * _smoothedMagnitude > LostMoveThresholdSquared) return;
            }

            _smoothedMagnitude = 0f;
            _smoothVelocity = 0f;
            Route(WorldActionTrigger.LostMove, tick, offsetUs);
        }

        private void Route(WorldActionTrigger trigger, ulong tick, int offsetUs)
        {
            foreach (var route in _action.Routes)
                if ((route.Trigger == trigger ||
                    (trigger == WorldActionTrigger.MoveStarted && route.Trigger == WorldActionTrigger.MoveTurnAround) ||
                    (trigger == WorldActionTrigger.LightAttackStarted && route.Trigger == WorldActionTrigger.LightAttackBuffered)) &&
                    TryTransition(route, tick, offsetUs))
                    return;
        }

        private void RouteContinuous(ulong tick, int offsetUs)
        {
            foreach (var route in _action.Routes)
                if ((route.Trigger == WorldActionTrigger.Automatic || (route.Trigger == WorldActionTrigger.MoveHeld && Pressed)) &&
                    TryTransition(route, tick, offsetUs))
                    return;
        }

        private bool TryTransition(WorldActionRoute route, ulong tick, int offsetUs)
        {
            if ((route.RequiresPressed && !Pressed) || (route.RequiresEvadeReleased && EvadePressed) ||
                (route.RequiresShortActionTime && PhaseUs > _shortMoveThresholdUs) ||
                (route.Trigger == WorldActionTrigger.MoveTurnAround && !MatchesTurnAround(route)))
                return false;

            int phase = PhaseUs;
            bool automatic = route.Trigger == WorldActionTrigger.Automatic;
            bool buffered = route.Trigger == WorldActionTrigger.LightAttackBuffered;
            foreach (var window in _action.Windows)
            {
                if (window.Automatic != automatic || window.Buffered != buffered || window.Tag != route.Window ||
                    phase < window.StartUs || phase >= window.EndUs)
                    continue;
                if (buffered)
                    _bufferedAttack ??= (route, window.EndUs);
                else
                    Start(_action.TransitionTo(route.TargetActionId), tick, offsetUs);
                return true;
            }
            return false;
        }

        private bool MatchesTurnAround(WorldActionRoute route)
        {
            float rawSq = _raw.LengthSquared(), residualSq = _residual.LengthSquared();
            if ((route.RequiresRawInput && rawSq <= LostMoveThresholdSquared) ||
                (route.RequiresResidualInput && residualSq <= RawMoveThresholdSquared) ||
                rawSq < LostMoveThresholdSquared || residualSq < LostMoveThresholdSquared)
                return false;

            // 使用单精度夹角，与 Unity 对精确 180 度的比较一致。
            float cosine = Math.Clamp(Vector2.Dot(_raw, _residual) / (float)Math.Sqrt(rawSq * residualSq), -1f, 1f);
            float angle = (float)Math.Acos(cosine) * 57.29578f;
            return angle >= route.TurnAroundAngle;
        }

        private void Start(WorldActionTransition edge, ulong tick, int offsetUs)
        {
            _fromActionId = _action.ActionId;
            _sourcePhaseUs = _motion.AnimationPhaseAt(_elapsedUs);
            SetAction(edge.TargetActionId, edge, _sourcePhaseUs);
            _elapsedUs = 0;
            _state = new WorldActionState(_state.Instance + 1, _action.ActionId, tick, offsetUs, edge.EntryUs, edge.EntryUs);
            if (edge.EntryUs < _action.FaceMoveOnEnterUntilUs && HasMoveDirection)
                Pose = new WorldActionPose(Pose.X, Pose.Z, WrapYaw(MoveYaw));
            ActionStarted?.Invoke(_state);
        }

        private void SetAction(int actionId, WorldActionTransition? edge, double sourcePhaseUs)
        {
            _bufferedAttack = null;
            _action = _actions[actionId];
            _motion = new WorldActionMotion(_action, edge, sourcePhaseUs);
            _completion = _action.CompleteActionId == 0 ? null : _action.TransitionTo(_action.CompleteActionId);
        }

        private void AdvanceMotion(int phaseUs, int dtUs, bool aiming)
        {
            var delta = _motion.At(_elapsedUs + dtUs) - _motion.At(_elapsedUs);
            _elapsedUs += dtUs;
            var filter = phaseUs < _action.FilterEndUs ? _action.LocalDeltaFilter : WorldMotionFilter.None;
            double x = filter is WorldMotionFilter.ZeroLocalX or WorldMotionFilter.ZeroLocalXZ ? 0 : delta.X;
            double z = filter is WorldMotionFilter.ZeroLocalZ or WorldMotionFilter.ZeroLocalXZ ? 0 : delta.Z;
            double yaw = Pose.Yaw;
            if (aiming)
            {
                var aim = _resolveCombatAim?.Invoke(Pose);
                if (aim.HasValue) yaw = aim.Value;
                else if (HasMoveDirection) yaw = MoveYaw;
            }
            else if (_action.TurnWithMoveDirection && phaseUs >= _action.TurnStartUs &&
                phaseUs < _action.ContinuousTurnEndUs && HasMoveDirection)
            {
                double turn = WrapYaw(MoveYaw - yaw);
                if (turn > 180) turn -= 360;
                yaw += turn * Math.Min(1, dtUs * _action.TurnSpeed / MicrosecondsPerSecond);
            }

            double angle = yaw * (Math.PI / 180);
            double sin = Math.Sin(angle), cos = Math.Cos(angle);
            double dx = cos * x + sin * z;
            double dz = -sin * x + cos * z;
            if (_action.StopAtObstacle && phaseUs < _action.FilterEndUs)
            {
                // 试点地图的障碍为权威矩形边界，截断整段位移以避免沿边界侧滑。
                double fraction = Math.Min(BoundaryFraction(Pose.X, dx), BoundaryFraction(Pose.Z, dz));
                dx *= fraction;
                dz *= fraction;
            }
            Pose = new WorldActionPose(
                Math.Clamp(Pose.X + dx, -_boundary, _boundary),
                Math.Clamp(Pose.Z + dz, -_boundary, _boundary),
                WrapYaw(yaw + delta.Yaw));
        }

        private double BoundaryFraction(double coordinate, double delta)
        {
            if (delta == 0d) return 1d;
            double limit = delta > 0d ? _boundary : -_boundary;
            return Math.Clamp((limit - coordinate) / delta, 0d, 1d);
        }

        private bool HasMoveDirection => _moveX * _moveX + _moveZ * _moveZ > 0.000001;
        private double MoveYaw => Math.Atan2(_moveX, _moveZ) * (180 / Math.PI);

        private static double WrapYaw(double degrees) => (degrees % 360 + 360) % 360;
    }
}
