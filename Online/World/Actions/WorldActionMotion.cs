#nullable enable
using System;

namespace Game.Online.Motion
{
    internal readonly struct WorldActionPose
    {
        public double X { get; }
        public double Z { get; }
        public double Yaw { get; }

        public WorldActionPose(double x, double z, double yaw)
        {
            X = x;
            Z = z;
            Yaw = yaw;
        }
    }

    internal readonly struct WorldLocalMotion
    {
        public double X { get; }
        public double Z { get; }
        public double Yaw { get; }

        public WorldLocalMotion(double x, double z, double yaw)
        {
            X = x;
            Z = z;
            Yaw = yaw;
        }

        public static WorldLocalMotion operator +(WorldLocalMotion a, WorldLocalMotion b) =>
            new(a.X + b.X, a.Z + b.Z, a.Yaw + b.Yaw);
        public static WorldLocalMotion operator -(WorldLocalMotion a, WorldLocalMotion b) =>
            new(a.X - b.X, a.Z - b.Z, a.Yaw - b.Yaw);
        public static WorldLocalMotion operator *(WorldLocalMotion motion, double scale) =>
            new(motion.X * scale, motion.Z * scale, motion.Yaw * scale);
    }

    /// <summary>用目标动画相位衔接过渡采样与循环根轨迹。</summary>
    internal sealed class WorldActionMotion
    {
        private readonly WorldActionDefinition _action;
        private readonly int _blendUs;
        private readonly WorldMotionSample[]? _lower;
        private readonly WorldMotionSample[]? _upper;
        private readonly double _weight;
        private readonly double _animationAtBlendEnd;
        private readonly WorldLocalMotion _motionAtBlendEnd;
        private readonly WorldLocalMotion _rawAtBlendEnd;

        public WorldActionMotion(WorldActionDefinition action, WorldActionTransition? transition = null, double sourcePhaseUs = 0)
        {
            _action = action;
            int entryUs = transition?.EntryUs ?? 0;
            _blendUs = transition?.BlendUs ?? 0;
            if (_blendUs > 0)
            {
                var curves = transition!.Samples;
                var index = LowerIndex(curves.Length, i => curves[i].SourcePhaseUs <= sourcePhaseUs);
                var lower = curves[index];
                var upper = curves[Math.Min(index + 1, curves.Length - 1)];
                _lower = lower.Motion;
                _upper = upper.Motion;
                if (upper.SourcePhaseUs > lower.SourcePhaseUs)
                    _weight = Math.Clamp((sourcePhaseUs - lower.SourcePhaseUs) / (upper.SourcePhaseUs - lower.SourcePhaseUs), 0, 1);

                _animationAtBlendEnd = Lerp(lower.Motion[^1].AnimationTimeUs, upper.Motion[^1].AnimationTimeUs);
                _motionAtBlendEnd = BlendMotion(_blendUs);
            }
            else
            {
                _animationAtBlendEnd = entryUs;
            }
            _rawAtBlendEnd = Raw(_animationAtBlendEnd);
        }

        public WorldLocalMotion At(long elapsedUs) => elapsedUs < _blendUs
            ? BlendMotion(elapsedUs)
            : _motionAtBlendEnd + (Raw(_animationAtBlendEnd + elapsedUs - _blendUs) - _rawAtBlendEnd);

        public double AnimationPhaseAt(long elapsedUs)
        {
            double time = elapsedUs < _blendUs
                ? Lerp(AnimationTime(_lower!, elapsedUs), AnimationTime(_upper!, elapsedUs))
                : _animationAtBlendEnd + elapsedUs - _blendUs;
            return _action.AnimationLoop ? time % _action.AnimationDurationUs : Math.Min(time, _action.AnimationDurationUs);
        }


        private WorldLocalMotion BlendMotion(long elapsedUs)
        {
            var lower = CurveMotion(_lower!, elapsedUs);
            return _weight == 0 ? lower : lower + (CurveMotion(_upper!, elapsedUs) - lower) * _weight;
        }

        private double Lerp(double a, double b) => a + (b - a) * _weight;

        private WorldLocalMotion Raw(double timeUs)
        {
            var raw = _action.RawMotion;
            if (!_action.AnimationLoop)
                return CurveMotion(raw, Math.Min(timeUs, _action.AnimationDurationUs));
            double duration = _action.AnimationDurationUs;
            double cycles = Math.Floor(timeUs / duration);
            return Decode(raw[^1]) * cycles + CurveMotion(raw, timeUs % duration);
        }

        private static WorldLocalMotion CurveMotion(WorldMotionSample[] samples, double timeUs)
        {
            var (a, b, t) = Bracket(samples, timeUs);
            var start = Decode(a);
            return start + (Decode(b) - start) * t;
        }

        private static double AnimationTime(WorldMotionSample[] samples, double timeUs)
        {
            var (a, b, t) = Bracket(samples, timeUs);
            return a.AnimationTimeUs + (b.AnimationTimeUs - a.AnimationTimeUs) * t;
        }

        private static (WorldMotionSample A, WorldMotionSample B, double Weight) Bracket(WorldMotionSample[] samples, double timeUs)
        {
            // 对累计轨迹插值，逐区间相减时自然保留循环净位移。
            int lo = 0, hi = samples.Length - 1;
            while (lo + 1 < hi)
            {
                int mid = (lo + hi) / 2;
                if (samples[mid].TimeUs <= timeUs) lo = mid;
                else hi = mid;
            }
            var a = samples[lo];
            var b = samples[hi];
            return (a, b, Math.Clamp((timeUs - a.TimeUs) / (b.TimeUs - a.TimeUs), 0, 1));
        }

        private static int LowerIndex(int length, Func<int, bool> atOrBefore)
        {
            int lo = 0, hi = length;
            while (lo + 1 < hi)
            {
                int mid = (lo + hi) / 2;
                if (atOrBefore(mid)) lo = mid;
                else hi = mid;
            }
            return lo;
        }

        private static WorldLocalMotion Decode(WorldMotionSample sample) =>
            new(sample.XMicrounits / 1_000_000d, sample.ZMicrounits / 1_000_000d, sample.YawMilliDegrees / 1000d);
    }
}
