using System.Numerics;
using System.Text.Json;
using Game.Online.Protocol;

namespace MServer.Online;

internal sealed record PartySwitchDefense(string Signal, int Weight, int EntryUs,
    (float X, float Z, float Yaw) StartPose, WorldPartyThreat Warning);

/// <summary>每支队伍独立解释地图预警。已消耗的拼刀契约绑定攻击者和播放实例。</summary>
internal sealed class PartyThreats
{
    private sealed record Source(WorldPartyThreat State, JsonElement Clip);
    private readonly Dictionary<long,Source> _sources = [];

    internal WorldPartyThreat Open(WorldPartyThreat data, JsonElement incoming, Func<string,bool> canPay)
    {
        using var json = JsonDocument.Parse(data.ClipDataJson);
        var clip = json.RootElement.Clone();
        var copy = data.Clone();
        var assist = incoming.Field("assistConfig");
        var action = assist.Number("SupportType") == 0
            ? assist.Field(clip.Number("ParryWeight") == 1 ? "ParryLight" : "ParryHeavy").Text("Action")
            : assist.Text("EvasionAidAction");
        copy.Signal = clip.Number("SignalType") == 0 && canPay(action) ? 0 : 1;
        _sources[copy.SourceEntityId] = new(copy,clip);
        return copy;
    }

    internal IEnumerable<WorldPartyThreat> Expired(ulong tick) =>
        _sources.Values.Where(s => tick > s.State.ExpiresTick).Select(s => s.State).ToArray();

    internal WorldPartyThreat? Remove(long source, ulong instance, string clip)
    {
        if (!_sources.TryGetValue(source,out var existing) || existing.State.SourceInstance != instance ||
            existing.State.ClipId != clip) return null;
        _sources.Remove(source);
        return new() { SourceEntityId=source, SourceInstance=instance, ClipId=clip, Closed=true };
    }

    internal PartySwitchDefense? Select(float x, float z, float yaw, ulong tick, JsonElement incoming)
    {
        Source? nearest = null;
        float best = float.PositiveInfinity;
        foreach (var s in _sources.Values)
        {
            if (tick > s.State.ExpiresTick) continue;
            var relative = new Vector2(x-s.State.X,z-s.State.Z);
            float distance = relative.Length();
            if (distance >= best || distance > Math.Max(25,s.Clip.Real("DetectionRadius"))) continue;
            double angle = s.Clip.Real("DetectionAngle");
            if (angle is > 0 and < 180 && distance > 0 &&
                Vector2.Dot(Rotate(Vector2.UnitY,s.State.Yaw),relative/distance) < Math.Cos(angle*Math.PI/360)) continue;
            nearest=s; best=distance;
        }
        if (nearest == null) return null;
        var model = nearest.Clip;
        var state = nearest.State;
        int weight = model.Number("ParryWeight",1);
        if (state.Signal != 0) return new("FallbackEvasionIn",weight,0,(x,z,yaw),state);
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
        double ready = assist.Real("ParryReadyDuration");
        if (ready <= 0) ready = .2;
        double remaining = Math.Max(0,((long)state.ImpactTick-(long)tick)*WorldSettings.StepUs/1e6);
        double entry = Math.Clamp(ready-remaining,0,ready);
        var origin = anchor-facing*(float)(assist.Real("ParryRootMotionZOffset")*(1-entry/ready));
        return new("ParryAidStart",weight,(int)Math.Round(entry*1e6),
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
