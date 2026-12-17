using System.Numerics;
using System.Text.Json;

namespace MServer.Online;

/// <summary>由物理采样和真实交互回调生成的每成员状态。切换控制权后丢弃旧按键。</summary>
internal sealed class PartyActionInputFacts
{
    internal sealed class Input
    {
        internal bool Pressed;
        internal Vector2 Value;
        internal readonly Queue<long> Taps = new();
    }

    internal sealed record Edge(string Definition, uint Phase, ulong Instance, long Time, uint Sequence, int? SampledUs)
    {
        internal HashSet<string>? EligibleRoutes;
        internal long CounterAgeMs = -1;
    }
    private readonly Dictionary<string, Input> _inputs = new(StringComparer.Ordinal);
    private readonly List<Edge> _edges = new();
    private Vector2 _smoothVelocity, _residualVelocity;
    private long _lastMotionTime = -1;
    internal Vector2 Raw, Smoothed, Residual;
    internal bool PendingExit;
    internal double? TargetDistance;
    internal bool TargetPositionFresh = true;
    internal int ParryWeight;
    internal long? PerfectEvadeAt;
    internal string Previous = "";
    internal long StartedAt;
    internal float ShortMoveTime, Deceleration, ResidualDuration;
    internal long LastPhysicalRelease = long.MinValue, LastSmoothedRelease = long.MinValue;
    private bool _rawReleaseConsumed, _smoothReleaseConsumed;
    private (ulong Instance, long Time)? _neutralMoveSample;
    internal bool TryGet(string guid, out Input? input) => _inputs.TryGetValue(guid, out input);

    internal Edge? Observe(string guid, uint phase, bool pressed, Vector2 value, ulong instance, long now,
        bool move, bool button, uint sequence = 0, int? sampledUs = null)
    {
        Tick(now);
        if (!_inputs.TryGetValue(guid, out var input)) _inputs.Add(guid, input = new());
        if (!input.Pressed && pressed && button && phase != PartyActionAuthority.BaselinePhase)
        {
            if (input.Taps.Count == 8) input.Taps.Dequeue();
            input.Taps.Enqueue(now);
        }
        if (move)
        {
            // 一次按住只使用本轮的移动边沿。松开再按不能让旧序号重新生效。
            if (input.Pressed != pressed)
                for (int i = _edges.Count - 1; i >= 0; --i)
                    if (_edges[i].Definition == guid) _edges.RemoveAt(i);
            if (pressed)
            {
                LastPhysicalRelease = LastSmoothedRelease = long.MinValue;
                _neutralMoveSample = null;
            }
            else if (phase == 4)
                _neutralMoveSample = value.LengthSquared() <= .0001f ? (instance, now) : null;
            if (input.Pressed && !pressed && phase != PartyActionAuthority.BaselinePhase)
            {
                LastPhysicalRelease = now;
                _rawReleaseConsumed = _smoothReleaseConsumed = false;
            }
            Raw = value;
            if (Raw.LengthSquared() > .01f) { Smoothed = Raw; _smoothVelocity = default; }
        }
        input.Pressed = pressed;
        input.Value = value;
        if (move && !pressed && phase != 2) return null;
        if (phase <= 3)
        {
            if (_edges.Count >= 128) _edges.RemoveAt(0);
            var edge = new Edge(guid, phase, instance, now, sequence, sampledUs);
            _edges.Add(edge);
            return edge;
        }
        return null;
    }

    internal IEnumerable<Edge> Edges(string guid, uint phase, ulong instance) =>
        _edges.Where(e => e.Definition == guid && e.Phase == phase && e.Instance == instance).Reverse();
    internal void Consume(Edge? edge) { if (edge != null) _edges.Remove(edge); }

    internal bool MatchesRelease(string name, long now, ulong? loopInstance)
    {
        // 仅允许循环自身的停步路由以当前物理采样恢复。基线不产生松键，非循环仍要求近期边沿。
        bool neutral = _neutralMoveSample is { } sample && loopInstance == sample.Instance &&
            now - sample.Time is >= 0 and <= 200;
        if (Raw.LengthSquared() > .01f || (!neutral && LastPhysicalRelease == long.MinValue)) return false;
        if (name == "LostRawMove") return !_rawReleaseConsumed && (neutral || now - LastPhysicalRelease <= 200);
        if (name != "LostMove" || _smoothReleaseConsumed) return false;
        if (LastSmoothedRelease != long.MinValue) return neutral || now - LastSmoothedRelease <= 200;
        // 客户端采集和可靠消息到达落在不同帧。只前视一个网络步长，且必须已有松键或本循环的中立采样。
        var velocity = _smoothVelocity;
        return Damp(Smoothed, default, ref velocity, Deceleration, WorldSettings.StepUs / 1_000_000f)
            .LengthSquared() <= .001f;
    }

    internal void ConsumeRelease(string name)
    {
        if (name == "LostMove") _smoothReleaseConsumed = true;
        if (name == "LostRawMove") _rawReleaseConsumed = true;
    }

    internal void Tick(long now)
    {
        if (_lastMotionTime < 0) { _lastMotionTime = now; return; }
        if (now <= _lastMotionTime) return;
        var dt = Math.Min(now - _lastMotionTime, 2000) / 1000f;
        _lastMotionTime = now;
        // Unity 的向量阻尼语义。短步推进避免跨多网络帧时一步衰减改变阈值事件。
        while (dt > 0)
        {
            var step = Math.Min(dt, .016667f);
            dt -= step;
            if (Raw.LengthSquared() <= .01f && Smoothed.LengthSquared() > .001f)
            {
                Smoothed = Damp(Smoothed, default, ref _smoothVelocity, Deceleration, step);
                if (Smoothed.LengthSquared() <= .001f)
                { Smoothed = _smoothVelocity = default; LastSmoothedRelease = now; }
            }
            Residual = Damp(Residual, Raw, ref _residualVelocity, ResidualDuration, step);
            if (Residual.LengthSquared() < .0001f && Raw.LengthSquared() <= .01f)
                Residual = _residualVelocity = default;
        }
    }

    private static Vector2 Damp(Vector2 value, Vector2 target, ref Vector2 velocity, float seconds, float dt)
    {
        if (seconds <= 0) { velocity = default; return target; }
        float omega = 2f / Math.Max(.0001f, seconds), x = omega * dt;
        float exp = 1f / (1f + x + .48f*x*x + .235f*x*x*x);
        var change = value - target;
        var temp = (velocity + omega * change) * dt;
        velocity = (velocity - omega * temp) * exp;
        var result = target + (change + temp) * exp;
        if (Vector2.Dot(target - value, result - target) <= 0) return result;
        velocity = default;
        return target;
    }

    internal void ClearInput()
    {
        _neutralMoveSample = null;
        _rawReleaseConsumed = _smoothReleaseConsumed = false;
        _inputs.Clear();
        _edges.Clear();
        Raw = Smoothed = Residual = _smoothVelocity = _residualVelocity = default;
        LastPhysicalRelease = LastSmoothedRelease = long.MinValue;
    }
}

internal static class PartyRouteConditions
{
    internal static bool AllOrAny(IEnumerable<JsonElement> conditions, int combine, Func<JsonElement,bool> evaluate,
        bool empty)
    {
        bool found = false;
        foreach (var condition in conditions)
        {
            found = true;
            bool pass = evaluate(condition);
            if (combine == 0 && !pass) return false;
            if (combine == 10 && pass) return true;
        }
        return found ? combine == 0 : empty;
    }

    internal static bool Evaluate(JsonElement condition, PartyActionInputFacts facts, long now, long counterAgeMs = -1)
    {
        bool Child(JsonElement c) => Evaluate(c, facts, now, counterAgeMs);
        switch (condition.Text("type"))
        {
            case "RouteModifierCheck":
                return Child(condition.Field("InputCondition")) != condition.Flag("Inverse");
            case "InputConditionRequirement":
                return Child(condition.Field("Condition")) != condition.Flag("Inverse");
            case "InputHeldCondition":
                return facts.TryGet(condition.Text("_input"), out var physical) &&
                    physical!.Pressed == condition.Flag("_expectedHeld");
            case "RouteConditionGroup":
            case "InputConditionGroup":
                var children = condition.Field("Conditions");
                return children.ValueKind == JsonValueKind.Array && children.GetArrayLength() != 0 &&
                    AllOrAny(children.EnumerateArray(), condition.Number("Combine"), Child, false) != condition.Flag("Inverse");
            case "HasMovementInputCondition":
                return (facts.Smoothed.LengthSquared() > .001f) == condition.Flag("Expected");
            case "Vector2MoveInputCondition":
                return facts.Smoothed.X >= condition.Real("XMin") && facts.Smoothed.X <= condition.Real("XMax") &&
                    facts.Smoothed.Y >= condition.Real("YMin") && facts.Smoothed.Y <= condition.Real("YMax");
            case "ShortMoveInputCondition": return now - facts.StartedAt <= facts.ShortMoveTime * 1000;
            case "MoveTurnAroundCondition":
                if (facts.Raw.LengthSquared() < .001f || facts.Residual.LengthSquared() < .001f) return false;
                var dot = Vector2.Dot(Vector2.Normalize(facts.Raw), Vector2.Normalize(facts.Residual));
                return Math.Acos(Math.Clamp(dot, -1, 1)) * 180 / Math.PI + 1e-5 >= condition.Real("MinAngle");
            case "TargetDistanceCondition":
                if (!facts.TargetPositionFresh) return false;
                int mode = condition.Number("Mode");
                if (!facts.TargetDistance.HasValue) return condition.Flag("TreatNoTargetAsMatch") || mode is 1 or 3;
                double distance = facts.TargetDistance.Value;
                double min = condition.Real("DistanceThreshold"), max = condition.Real("MaxDistance");
                return mode switch { 0 => distance < min, 1 => distance >= min, 2 => distance >= min && distance <= max,
                    3 => distance < min || distance > max, _ => false };
            case "KeyTapCountCondition":
                if (!facts.TryGet(condition.Text("Input"), out var input)) return false;
                double since = condition.Number("WindowMode") == 10 ? facts.StartedAt : now - 1000 * condition.Real("WindowDuration");
                int count = input!.Taps.Count(t => t >= since && t <= now);
                int wanted = condition.Number("ThresholdCount");
                return condition.Number("Operator") switch { 0 => count == wanted, 1 => count != wanted,
                    2 => count < wanted, 3 => count <= wanted, 4 => count > wanted, 5 => count >= wanted, _ => false };
            case "PerfectEvadeCounterCondition":
                return counterAgeMs >= 0 && counterAgeMs < condition.Real("Seconds") * 1000;
            case "ParryWeightCondition": return facts.ParryWeight == condition.Number("ExpectedWeight");
            case "SwitchOutPendingCondition": return facts.PendingExit;
            default: throw new InvalidDataException($"未发布的路由条件 {condition.Text("type")}。");
        }
    }
}
