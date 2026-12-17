using System.Numerics;
using System.Text.Json;
using Game.Online.Protocol;

namespace MServer.Online;

internal sealed record PartySwitchDefense(string Signal, int Weight, int EntryUs, string StartAction,
    (float X, float Z, float Yaw) StartPose, WorldPartyThreat Warning);

/// <summary>每支队伍独立解释地图预警。已消耗的拼刀契约绑定攻击者和播放实例。</summary>
internal sealed class PartyThreats
{
    private const ulong ReceiveGraceTicks = 3;
    // SwitchPressTick 来自插值画面，已落后世界时钟两帧（OnlinePartyThreats.RenderDelayUs）。
    // 仅计算按键年龄时计入显示延迟，预警有效区间和伤害结算点保持不变。
    private const ulong PresentationDelayTicks = 2;

    // 网络回调看到的是最后一个已推进的 Tick。最后可收包 Tick 结束后再正式结算。
    internal static ulong SettlementTick(ulong impactTick) => impactTick + ReceiveGraceTicks + 1;
    private sealed record Source(WorldPartyThreat State, JsonElement Clip, ulong OpenTick);
    private readonly Dictionary<long,Source> _sources = [];

    internal WorldPartyThreat Open(WorldPartyThreat data, JsonElement incoming, Func<string,bool> canPay, ulong tick)
    {
        using var json = JsonDocument.Parse(data.ClipDataJson);
        var clip = json.RootElement.Clone();
        var copy = data.Clone();
        var assist = incoming.Field("assistConfig");
        var action = assist.Number("SupportType") == 0
            ? assist.Field(clip.Number("ParryWeight") == 1 ? "ParryLight" : "ParryHeavy").Text("Action")
            : assist.Text("EvasionAidAction");
        copy.Signal = clip.Number("SignalType") == 0 && canPay(action) ? 0 : 1;
        _sources[copy.SourceEntityId] = new(copy,clip,tick);
        return copy;
    }

    // 已接刀的契约和预警持有同一份状态。延长命中时刻时保留最初开放时间与消耗资格。
    internal WorldPartyThreat? Retime(long entity, ulong instance, string clip, ulong impact, ulong expires)
    {
        if (!_sources.TryGetValue(entity, out var source) || source.State.SourceInstance != instance ||
            source.State.ClipId != clip || impact <= source.State.ImpactTick) return null;
        source.State.ImpactTick = impact;
        source.State.ExpiresTick = expires;
        return source.State;
    }

    internal IEnumerable<WorldPartyThreat> Expired(ulong tick) =>
        _sources.Values.Where(s => tick >= SettlementTick(s.State.ImpactTick)).Select(s => s.State).ToArray();

    internal ulong SettlementTick(long entity, ulong instance, ulong tick)
    {
        if (_sources.TryGetValue(entity, out var source) && source.State.SourceInstance == instance &&
            tick >= source.State.ImpactTick && tick < SettlementTick(source.State.ImpactTick))
            return SettlementTick(source.State.ImpactTick);
        return tick;
    }

    internal WorldPartyThreat? Remove(long source, ulong instance, string clip)
    {
        if (!_sources.TryGetValue(source,out var existing) || existing.State.SourceInstance != instance ||
            existing.State.ClipId != clip) return null;
        _sources.Remove(source);
        return new() { SourceEntityId=source, SourceInstance=instance, ClipId=clip, Closed=true };
    }

    internal PartySwitchDefense? Select(float x, float z, float yaw, ulong tick, JsonElement incoming, string startAction,
        int parryWindowStartUs, WorldPartyThreatKey key, ulong pressedTick, Func<int, bool> canPay,
        Action<string>? trace = null)
    {
        Source? nearest = null;
        float best = float.PositiveInfinity;
        foreach (var s in _sources.Values)
        {
            if (s.State.SourceEntityId != key.SourceEntityId || s.State.SourceInstance != key.SourceInstance ||
                s.State.ClipId != key.ClipId) continue;
            trace?.Invoke($"defense-candidate tick={tick} enemy={s.State.SourceEntityId}/{s.State.SourceInstance} clip={s.State.ClipId} impact={s.State.ImpactTick} expires={s.State.ExpiresTick} signal={s.State.Signal} pose={x:F2},{z:F2} origin={s.State.X:F2},{s.State.Z:F2}");
            if (pressedTick < s.OpenTick || pressedTick >= s.State.ExpiresTick ||
                pressedTick > tick || tick - pressedTick > ReceiveGraceTicks + PresentationDelayTicks ||
                tick >= SettlementTick(s.State.ImpactTick))
            {
                trace?.Invoke($"defense-skipped reason=expired press={pressedTick} open={s.OpenTick}");
                continue;
            }
            var relative = new Vector2(x-s.State.X,z-s.State.Z);
            float distance = relative.Length();
            if (distance >= best || distance > Math.Max(25,s.Clip.Real("DetectionRadius")))
            {
                trace?.Invoke($"defense-skipped reason=distance distance={distance:F2} closest={best:F2}");
                continue;
            }
            double angle = s.Clip.Real("DetectionAngle");
            if (angle is > 0 and < 180 && distance > 0 &&
                Vector2.Dot(Rotate(Vector2.UnitY,s.State.Yaw),relative/distance) < Math.Cos(angle*Math.PI/360))
            {
                trace?.Invoke($"defense-skipped reason=angle angle={angle:F1}");
                continue;
            }
            nearest=s; best=distance;
        }
        if (nearest == null)
        {
            trace?.Invoke($"defense-unavailable reason=no-eligible-warning tick={tick} warnings={_sources.Count}");
            return null;
        }
        var model = nearest.Clip;
        var state = nearest.State;
        int weight = model.Number("ParryWeight",1);
        if (model.Number("SignalType") != 0 || !canPay(weight))
            return new("FallbackEvasionIn",weight,0,"",(x,z,yaw),state);
        if (startAction.Length == 0)
        {
            trace?.Invoke("defense-unavailable reason=no-usable-parry-start");
            return null;
        }
        var assist = incoming.Field("assistConfig");
        var sourcePos = new Vector2(state.X,state.Z);
        var actor = new Vector2(x,z);
        var local = Rotate(actor-sourcePos,-state.Yaw);
        var offset = PartyHitTimeline.Vec(model.Field("ClashPositionOffset"));
        var clash = new Vector2(offset.X,offset.Z);
        Vector2 anchor = InPlace(model,local,clash) ? actor : sourcePos + Rotate(clash,state.Yaw);
        var facing = sourcePos-anchor;
        if (facing.LengthSquared() < .001f) facing=Rotate(Vector2.UnitY,yaw);
        else facing=Vector2.Normalize(facing);
        long remainingUs = Math.Max(0L, (long)state.ImpactTick - (long)tick) * WorldSettings.StepUs;
        int entry = (int)Math.Max(0, parryWindowStartUs - remainingUs);
        double remainingRatio = parryWindowStartUs == 0 ? 0 : 1d - (double)entry / parryWindowStartUs;
        var origin = anchor - facing * (float)(assist.Real("ParryRootMotionZOffset") * remainingRatio);
        return new("ParryAidStart",weight,entry,startAction,
            (origin.X,origin.Y,(float)(Math.Atan2(facing.X,facing.Y)*180/Math.PI)),state);
    }

    private static bool InPlace(JsonElement clip, Vector2 local, Vector2 clash)
    {
        if (!clip.Flag("AllowInPlaceParry") || clash.Length() < .001f) return false;
        var center = PartyHitTimeline.Vec(clip.Field("CoverageCenterOffset"));
        var shape = clip.Field("CoverageShape");
        var v = local - new Vector2(center.X,center.Z);
        var radius=v.Length();
        if (shape.Number("shapeType") != 3 || radius < clip.Real("RestrictedInnerRadius") ||
            radius > shape.Real("radius") || -center.Y > shape.Real("height")/2 ||
            1.8-center.Y < -shape.Real("height")/2 || radius > 0 && v.Y/radius < Math.Cos(shape.Real("angle")*Math.PI/360)) return false;
        var axis=Vector2.Normalize(clash); float projection=Vector2.Dot(local,axis);
        double tolerance=clip.Real("InPlaceLineTolerance",.5);
        return projection >= 0 && projection <= clash.Length()+tolerance && (local-projection*axis).Length() <= tolerance;
    }

    private static Vector2 Rotate(Vector2 v, double degrees)
    {
        var (sin,cos)=Math.SinCos(degrees*Math.PI/180);
        return new((float)(v.X*cos+v.Y*sin),(float)(v.Y*cos-v.X*sin));
    }
}
