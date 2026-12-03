#nullable enable
using System;
using System.Numerics;

namespace Game.Online.Motion
{
    internal enum WorldActionTrigger { MoveStarted, MoveHeld, LostRawMove, LightAttackStarted, Automatic, LostMove, EvadeStarted, MoveTurnAround, LightAttackBuffered, MovePerformed, MoveHoldPerformed }
    internal enum WorldMotionFilter { None, ZeroLocalX, ZeroLocalZ, ZeroLocalXZ }
    internal enum WorldMoveIntentKind { Start, Direction, Release, Performed, Held }

    internal struct WorldActionInterval
    {
        public int StartUs { get; set; }
        public int EndUs { get; set; }

        public bool Contains(int phaseUs) => phaseUs >= StartUs && phaseUs < EndUs;
    }

    internal sealed class WorldActionWindow
    {
        public string Tag { get; set; } = string.Empty;
        public int StartUs { get; set; }
        public int EndUs { get; set; }
        public bool Automatic { get; set; }
        public bool Buffered { get; set; }
    }

    internal sealed class WorldActionRoute
    {
        public int Order { get; set; }
        public int Priority { get; set; }
        public WorldActionTrigger Trigger { get; set; }
        public string Window { get; set; } = string.Empty;
        public bool RequiresPressed { get; set; }
        public bool RequiresEvadeReleased { get; set; }
        public bool RequiresShortActionTime { get; set; }
        public float TurnAroundAngle { get; set; }
        public bool RequiresRawInput { get; set; }
        public bool RequiresResidualInput { get; set; }
        public int TargetActionId { get; set; }
    }

    internal struct WorldMotionSample
    {
        public int TimeUs { get; set; }
        public int AnimationTimeUs { get; set; }
        public int XMicrounits { get; set; }
        public int ZMicrounits { get; set; }
        public int YawMilliDegrees { get; set; }
    }

    internal sealed class WorldBlendCurve
    {
        public int SourcePhaseUs { get; set; }
        public WorldMotionSample[] Motion { get; set; } = Array.Empty<WorldMotionSample>();
    }

    internal sealed class WorldActionTransition
    {
        public int TargetActionId { get; set; }
        public int BlendUs { get; set; }
        public int EntryUs { get; set; }
        public int CompletionExitUs { get; set; }
        public WorldBlendCurve[] Samples { get; set; } = Array.Empty<WorldBlendCurve>();
    }

    internal sealed class WorldActionDefinition
    {
        public int ActionId { get; set; }
        public int DurationUs { get; set; }
        public bool Loop { get; set; }
        public int AnimationDurationUs { get; set; }
        public bool AnimationLoop { get; set; }
        public int AnimationOffsetUs { get; set; }
        public int CompleteActionId { get; set; }
        public WorldMotionFilter LocalDeltaFilter { get; set; }
        public int FilterEndUs { get; set; }
        public bool StopAtObstacle { get; set; }
        public bool TurnWithMoveDirection { get; set; }
        public double TurnSpeed { get; set; }
        public int TurnStartUs { get; set; }
        public int TurnEndUs { get; set; }
        public int ContinuousTurnEndUs => TurnEndUs > 0 ? TurnEndUs : DurationUs;
        public int FaceMoveOnEnterUntilUs { get; set; }
        public WorldActionInterval[] PerfectEvadeWindows { get; set; } = Array.Empty<WorldActionInterval>();
        public WorldActionWindow[] Windows { get; set; } = Array.Empty<WorldActionWindow>();
        public WorldActionRoute[] Routes { get; set; } = Array.Empty<WorldActionRoute>();
        public WorldActionTransition[] Transitions { get; set; } = Array.Empty<WorldActionTransition>();
        public WorldMotionSample[] RawMotion { get; set; } = Array.Empty<WorldMotionSample>();

        internal (int AimUntilUs, int[] SamplesUs)? CombatTiming { get; set; }

        public WorldActionTransition TransitionTo(int targetId)
        {
            foreach (var edge in Transitions)
                if (edge.TargetActionId == targetId)
                    return edge;
            throw new InvalidOperationException($"动作 {ActionId} 缺少到 {targetId} 的过渡。");
        }

        public int CompletionBoundaryUs
        {
            get
            {
                if (CompleteActionId == 0) return DurationUs;
                int earlyExit = TransitionTo(CompleteActionId).CompletionExitUs;
                return earlyExit > 0 ? earlyExit : DurationUs;
            }
        }

        public void SortRoutes() => Array.Sort(Routes, static (a, b) =>
        {
            int priority = b.Priority.CompareTo(a.Priority);
            return priority != 0 ? priority : a.Order.CompareTo(b.Order);
        });
    }

    internal readonly struct WorldMoveIntent
    {
        public WorldMoveIntentKind Kind { get; }
        public uint Generation { get; }
        public uint SampleSequence { get; }
        public float X { get; }
        public float Z { get; }

        public Vector2 Raw { get; }

        public WorldMoveIntent(WorldMoveIntentKind kind, uint generation, uint sampleSequence, float x, float z, Vector2? raw = null)
        {
            Kind = kind;
            Generation = generation;
            SampleSequence = sampleSequence;
            X = x;
            Z = z;
            Raw = raw ?? new Vector2(x, z);
        }
    }

    internal readonly struct WorldActionState
    {
        public ulong Instance { get; }
        public int ActionId { get; }
        public ulong StartedTick { get; }
        public int StartOffsetUs { get; }
        public int EntryUs { get; }
        public int PhaseUs { get; }

        public WorldActionState(ulong instance, int actionId, ulong startedTick, int startOffsetUs, int entryUs, int phaseUs)
        {
            Instance = instance;
            ActionId = actionId;
            StartedTick = startedTick;
            StartOffsetUs = startOffsetUs;
            EntryUs = entryUs;
            PhaseUs = phaseUs;
        }
    }

    internal readonly struct WorldMotionCheckpoint
    {
        public readonly WorldActionPose Pose;
        public readonly WorldActionState Action;
        public readonly long ElapsedUs;
        public readonly int FromActionId;
        public readonly double SourcePhaseUs;
        public readonly uint Generation;
        public readonly uint SampleSequence;
        public readonly bool Pressed;
        public readonly double MoveX;
        public readonly double MoveZ;
        public readonly float SmoothedMagnitude;
        public readonly float SmoothVelocity;
        public readonly bool EvadePressed;
        public readonly Vector2 Raw;
        public readonly Vector2 Residual;
        public readonly Vector2 ResidualVelocity;

        public WorldMotionCheckpoint(WorldActionPose pose, WorldActionState action, long elapsedUs, int fromActionId,
            double sourcePhaseUs, uint generation, uint sampleSequence, bool pressed, double moveX, double moveZ,
            float smoothedMagnitude = 0f, float smoothVelocity = 0f, bool evadePressed = false,
            Vector2 raw = default, Vector2 residual = default, Vector2 residualVelocity = default)
        {
            Pose = pose;
            Action = action;
            ElapsedUs = elapsedUs;
            FromActionId = fromActionId;
            SourcePhaseUs = sourcePhaseUs;
            Generation = generation;
            SampleSequence = sampleSequence;
            Pressed = pressed;
            MoveX = moveX;
            MoveZ = moveZ;
            SmoothedMagnitude = smoothedMagnitude;
            SmoothVelocity = smoothVelocity;
            EvadePressed = evadePressed;
            Raw = raw;
            Residual = residual;
            ResidualVelocity = residualVelocity;
        }
    }
}
