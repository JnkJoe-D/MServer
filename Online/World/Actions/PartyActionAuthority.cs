using System.Numerics;
using System.Text.Json;
using Game.Online.Protocol;

namespace MServer.Online;

/// <summary>队伍唯一的路由和资源裁决。输入、受击等外部事实先登记，客户端提交的目标仅用于核对胜出结果。</summary>
internal sealed class PartyActionAuthority
{
    internal const uint BaselinePhase = 5;
    private const int WireStepUs = WorldSettings.StepUs;
    private readonly PartyActionCatalog _catalog;
    private readonly int[] _slots;
    private readonly Dictionary<int,PartyActionInputFacts> _members = [];
    private readonly Dictionary<(int Role,string Trigger),long> _grants = [];
    private readonly Dictionary<(int Role, string Target), ulong> _reactionInstances = [];
    private readonly Dictionary<int,(ulong Instance,long Expires)> _returnToRoot = [];
    private readonly Dictionary<(int Role,ulong Instance,string Key,int Index),int> _uses = [];
    private readonly PartySkillResources _resources;
    private readonly HashSet<int> _skip = [];
    private long _lastSwitch = -1000;
    public int ActiveRole { get; private set; }
    internal Func<int,int,PartySwitchDefense?>? SelectDefense;
    internal PartySwitchDefense? LastSwitchDefense { get; private set; }
    internal bool CanUseSkill(int role, string asset) =>
        _catalog.HasAction(asset) && _resources.CanCommit(role, _catalog.Action(asset).Data.Number("id"));

    internal PartyActionAuthority(PartyActionCatalog catalog, int active, IReadOnlyList<int> owned)
    {
        _catalog = catalog;
        _slots = catalog.Data.GetProperty("teamSlots").EnumerateArray().Select(x => x.GetInt32())
            .Where(owned.Contains).Distinct().ToArray();
        if (!_slots.Contains(active)) throw new InvalidDataException("入场角色未在发布队伍中。");
        ActiveRole = active;
        _resources = new(catalog, _slots);
        foreach (var role in _slots)
        {
            var config = catalog.Definition(role).Data.Field("inputConfig");
            _members.Add(role, new()
            {
                ShortMoveTime = (float)config.Real("MoveShortInputThreshold", .2),
                Deceleration = (float)config.Real("MoveInputDecelerationDuration", .08),
                ResidualDuration = (float)config.Real("MoveInputResidualDuration", .12)
            });
        }
    }

    internal int? NextRole(int role, int direction = 1)
    {
        if (_slots.Length < 2) return null;
        int index = (Array.IndexOf(_slots,role) + direction + _slots.Length) % _slots.Length;
        int next = _slots[index];
        return _resources.IsAlive(next) ? next : null;
    }

    internal void ObserveInput(int role, string guid, uint phase, bool pressed, float x, float y, ulong instance, long nowMs,
        uint sequence = 0, int? sampledUs = null, string? sourceGuid = null, long? serverTimeMs = null)
    {
        var symbol = _catalog.Symbol(guid);
        if (role != ActiveRole || phase > BaselinePhase || symbol.Text("type") != "InputDefinition") return;
        var facts = _members[role];
        var edge = facts.Observe(guid, phase, pressed, new Vector2(x,y), instance, nowMs,
            symbol.Text("name") == "Move", symbol.Number("valueKind") == 0, sequence, sampledUs);
        if (edge == null || sourceGuid == null || sampledUs == null) return;
        var source = _catalog.Action(sourceGuid);
        _resources.Tick(role, serverTimeMs ?? nowMs);
        if (facts.StartedAt == 0) facts.StartedAt = nowMs - sampledUs.Value / 1000;
        edge.EligibleRoutes = new(StringComparer.Ordinal);
        foreach (var route in EffectiveRoutes(source, facts.Previous))
        {
            var trigger = route.Field("trigger");
            if (trigger.Text("type") != "IntentCommandTrigger" || trigger.Text("RequiredInput") != guid ||
                trigger.Number("RequiredPhase") != phase || !PassesConditions(route, trigger, facts, nowMs)) continue;
            var window = trigger.Field("RequiredWindow");
            if (!source.Windows.Any(w => w.Field("data").Field("routewindow").Text("type") == window.Text("type") &&
                w.Field("data").Field("routewindow").Text("Tag") == window.Text("Tag") &&
                sampledUs >= w.Number("startUs") - 2 && sampledUs < w.Number("endUs"))) continue;
            var targets = Targets(role, instance, route).ToArray();
            if (targets.Length == 0) continue;
            var action = targets.FirstOrDefault(t => t.Data.Text("type") == "ActionRouteTarget").Data.Text("Action");
            if (CanCommit(role, route, action)) edge.EligibleRoutes.Add(RouteKey(route));
        }
    }

    internal void GrantEvent(int role, string guid, long expiresAt) => _grants[(role,"event:"+guid)] = expiresAt;
    internal void GrantDirect(int role, string guid, long expiresAt, ulong instance = 1)
    {
        _reactionInstances[(role,guid)] = instance;
        _grants[(role,"direct:"+guid)] = expiresAt;
    }
    internal void PermitExitInterruption(int role, ulong instance, long now) => _returnToRoot[role] = (instance, now + 2500);
    internal void SetTargetDistance(int role, double? distance, bool fresh)
    {
        _members[role].TargetDistance = distance;
        _members[role].TargetPositionFresh = fresh;
    }
    internal void SetParryWeight(int role, int weight) => _members[role].ParryWeight = weight;
    internal void ModifyResource(int role, int attribute, double amount) => _resources.Modify(role, attribute, amount);
    internal IReadOnlyDictionary<int,double> Resources(int role) => _resources.Snapshot(role);
    internal bool ConsumeSkip(int role) => _skip.Remove(role);

    internal bool TryAccept(int role, string sourceGuid, int elapsedUs, WorldPartyActionIntent request, long nowMs, out int entryUs, long? inputClock = null)
    {
        entryUs = 0;
        if (!_members.TryGetValue(role, out var facts) || !_catalog.HasAction(sourceGuid) ||
            request.TargetGuid.Length != 0 && !_catalog.HasAction(request.TargetGuid)) return false;
        long decisionTime = inputClock ?? nowMs;
        if (facts.StartedAt == 0) facts.StartedAt = decisionTime - elapsedUs / 1000;
        facts.Tick(decisionTime);
        _resources.Tick(role, nowMs);
        var source = _catalog.Action(sourceGuid);
        var target = request.TargetGuid;
        int phase = request.SourcePhaseUs;
        if (request.Trigger == "return-root")
        {
            if (target != _catalog.Root(role) || !_returnToRoot.TryGetValue(role, out var grant) ||
                grant.Instance != request.SourceInstance || nowMs > grant.Expires) return false;
            _returnToRoot.Remove(role);
        }
        else if (request.Trigger == "complete")
        {
            var mode = source.Data.Number("completeMode");
            string expected = mode == 20 ? source.Data.Text("completeGuid") : "";
            if (expected.Length == 0) expected = _catalog.Root(role);
            var transition = source.Transitions.GetValueOrDefault(expected);
            int exit = mode == 20 ? transition.Number("exitUs", -1) : -1;
            if (source.Loop && exit < 0 || mode == 10 || target != expected ||
                phase + 2 < (exit >= 0 ? Math.Min(exit, source.Duration) : source.Duration)) return false;
        }
        else
        {
            var inputEvent = request.Trigger.StartsWith("input:", StringComparison.Ordinal);
            if (role != ActiveRole && !facts.PendingExit && !HasGrant(role, request, nowMs)) return false;
            int priority = int.MinValue;
            JsonElement winner = default;
            PartyActionInputFacts.Edge? captured = null;
            foreach (var route in EffectiveRoutes(source, facts.Previous))
            {
                var trigger = route.Field("trigger");
                if (!TriggerMatches(role, trigger, request, facts, nowMs)) continue;
                var matching = inputEvent ? facts.Edges(request.Trigger[6..],request.Phase,request.SourceInstance) : [];
                bool window = false;
                PartyActionInputFacts.Edge? edge = null;
                if (inputEvent)
                {
                    foreach (var candidate in matching)
                    {
                        if (request.InputSequence != 0 && candidate.Sequence != request.InputSequence) continue;
                        if (candidate.EligibleRoutes != null && !candidate.EligibleRoutes.Contains(RouteKey(route))) continue;
                        if (!MatchesWindow(source, trigger, phase, candidate, decisionTime)) continue;
                        edge = candidate;
                        window = true;
                        break;
                    }
                }
                else window = MatchesWindow(source, trigger, phase, null, nowMs);
                if (!window || !PassesConditions(route, trigger, facts, decisionTime)) continue;
                var targets = Targets(role, request.SourceInstance, route).ToArray();
                if (targets.Length == 0) continue;
                var action = targets.FirstOrDefault(p => p.Data.Text("type") == "ActionRouteTarget").Data.Text("Action");
                if (request.Trigger == "direct" && action != target) continue;
                if (!CanCommit(role, route, action)) continue;
                int p = route.Number("priority");
                if (winner.ValueKind != JsonValueKind.Undefined && p <= priority) continue;
                winner = route; captured = edge; priority = p;
            }
            if (winner.ValueKind != JsonValueKind.Object || RouteKey(winner) != request.RouteKey) return false;
            var selected = Targets(role, request.SourceInstance, winner).ToArray();
            string selectedAction = selected.FirstOrDefault(p => p.Data.Text("type") == "ActionRouteTarget").Data.Text("Action");
            if (selectedAction != target) return false;
            facts.Consume(captured);
            if (request.Trigger.StartsWith("event:", StringComparison.Ordinal))
                facts.ConsumeRelease(_catalog.Symbol(request.Trigger[6..]).Text("name"));
            if (request.Trigger.StartsWith("event:",StringComparison.Ordinal) || request.Trigger == "direct")
                _grants.Remove((role, GrantKey(request)));
            foreach (var commit in winner.Items("commits"))
                if (selectedAction.Length != 0) _resources.Commit(role, _catalog.Action(selectedAction).Data.Number("id"));
            foreach (var item in selected)
            {
                var key = (role, request.SourceInstance, request.RouteKey, item.Index);
                _uses[key] = _uses.GetValueOrDefault(key) + 1;
                if (item.Data.Text("type") == "EventRouteTarget") ExecuteEvent(role, item.Data.Number("RouteExecuteEvent"), request, nowMs);
            }
        }
        if (target.Length != 0)
        {
            _skip.Remove(role);
            entryUs = Math.Max(0, source.Transitions.GetValueOrDefault(target).Number("entryUs", 0));
            facts.Previous = sourceGuid;
            facts.StartedAt = decisionTime;
            foreach (var key in _uses.Keys.Where(k => k.Role == role).ToArray()) _uses.Remove(key);
            if (target == _catalog.Root(role) && role != ActiveRole) facts.PendingExit = false;
        }
        return true;
    }

    private IEnumerable<JsonElement> EffectiveRoutes(PartyActionCatalog.ActionAsset current, string previousGuid)
    {
        int mode = current.Data.Number("inheritMode");
        if (mode == 0 || previousGuid.Length == 0) return current.Routes;
        var inherited = _catalog.Action(previousGuid).Routes.Where(r => !r.Items("targets").Any(t => t.Text("Action") == current.Guid));
        return mode switch { 10 => inherited.Concat(current.Routes), 20 => current.Routes.Concat(inherited), 30 => inherited,
            _ => throw new InvalidDataException("无效的路由继承方式。") };
    }

    private static bool PassesConditions(JsonElement route, JsonElement trigger, PartyActionInputFacts facts, long now) =>
        PartyRouteConditions.AllOrAny(trigger.Items("InputConditions"), trigger.Number("ConditionCombine"),
            c => PartyRouteConditions.Evaluate(c, facts, now), true) &&
        PartyRouteConditions.AllOrAny(route.Items("conditions"), route.Number("combination"),
            c => PartyRouteConditions.Evaluate(c, facts, now), true);

    private bool CanCommit(int role, JsonElement route, string action) =>
        route.Items("commits").All(c => c.Text("type") == "SkillCostOperation" &&
            (action.Length == 0 || _resources.CanCommit(role, _catalog.Action(action).Data.Number("id"))));

    private static string RouteKey(JsonElement route) => route.Text("routeKey");
    private IEnumerable<(int Index, JsonElement Data)> Targets(int role, ulong instance, JsonElement route)
    {
        int i = -1;
        foreach (var t in route.Items("targets"))
        {
            i++;
            bool action = t.Text("type") == "ActionRouteTarget";
            if (action ? t.Text("Action").Length == 0 : t.Number("RouteExecuteEvent") == 0) continue;
            int max = action ? 1 : t.Number("_executeCountLimit",1);
            if (max <= 0 || _uses.GetValueOrDefault((role,instance,RouteKey(route),i)) < max) yield return (i,t);
        }
    }

    private bool TriggerMatches(int role, JsonElement trigger, WorldPartyActionIntent request, PartyActionInputFacts facts, long now)
    {
        switch (trigger.Text("type"))
        {
            case "IntentCommandTrigger":
                var guid = trigger.Text("RequiredInput");
                return role == ActiveRole && request.Trigger == "input:"+guid && request.Phase == trigger.Number("RequiredPhase") &&
                    (request.Phase != 3 || facts.TryGet(guid,out var state) && state!.Pressed);
            case "AutoTransitionTrigger": return request.Trigger == "auto" && (!request.HasWindowTiming ||
                (request.WindowTiming == trigger.Number("Timing") && request.WindowTag == trigger.Field("RequiredWindow").Text("Tag")));
            case "DirectAssetTrigger": return request.Trigger == "direct" && HasGrant(role,request,now);
            case "SystemEventTrigger":
                string evt = trigger.Text("EventType");
                if (request.Trigger != "event:"+evt) return false;
                if (HasGrant(role,request,now)) return true;
                return facts.MatchesRelease(_catalog.Symbol(evt).Text("name"), now);
            default: return false;
        }
    }

    private static bool MatchesWindow(PartyActionCatalog.ActionAsset source, JsonElement trigger, int phase,
        PartyActionInputFacts.Edge? input, long now)
    {
        var required = trigger.Field("RequiredWindow");
        string tag = required.Text("Tag");
        if (tag.Length == 0) return trigger.Text("type") is "DirectAssetTrigger" or "SystemEventTrigger";
        string kind = required.Text("type");
        foreach (var clip in source.Windows)
        {
            var window = clip.Field("data").Field("routewindow");
            if (tag != window.Text("Tag") || kind != window.Text("type")) continue;
            int start = clip.Number("startUs"), end = clip.Number("endUs");
            if (kind == "AutoRouteWindow")
            {
                bool match = trigger.Number("Timing") switch
                {
                    10 => Math.Abs(phase - start) <= WireStepUs, 20 => Math.Abs(phase - end) <= WireStepUs,
                    _ => phase >= start && phase <= end
                };
                if (match) return true;
            }
            else if (kind == "BufferRouteWindow")
            {
                if (Math.Abs(phase - end) > WireStepUs) continue;
                long sampled = input?.SampledUs ?? (input == null ? phase : phase - (now - input.Time) * 1000);
                if (input?.SampledUs != null && Math.Abs(phase - sampled - (now - input.Time) * 1000) > 2L * WireStepUs) continue;
                if (sampled >= start - 2 && sampled < end) return true;
            }
            else if (kind == "ExecuteRouteWindow" && phase >= start - 2 && phase <= end + 2 &&
                (input == null || now - input.Time <= 2 * WireStepUs / 1000)) return true;
        }
        return false;
    }

    private static string GrantKey(WorldPartyActionIntent r) => r.Trigger == "direct" ? "direct:"+r.TargetGuid : r.Trigger;
    private bool HasGrant(int role, WorldPartyActionIntent r, long now) =>
        (r.Trigger != "direct" || _reactionInstances.GetValueOrDefault((role,r.TargetGuid)) == r.SourceInstance) &&
        _grants.TryGetValue((role,GrantKey(r)),out var expires) && expires >= now;

    // 待命循环允许两端相位不同。全程开放的输入窗口仍以权威相位参与完整候选竞争。
    internal bool UsesWholeRootWindow(int role, string guid, WorldPartyActionIntent request, long now)
    {
        if (guid != _catalog.Root(role)) return false;
        var source = _catalog.Action(guid);
        var route = source.Routes.FirstOrDefault(r => RouteKey(r) == request.RouteKey);
        var trigger = route.Field("trigger");
        var required = trigger.Field("RequiredWindow");
        bool matches = trigger.Text("type") switch
        {
            "DirectAssetTrigger" => request.Trigger == "direct" && HasGrant(role, request, now),
            "SystemEventTrigger" => request.Trigger == "event:" + trigger.Text("EventType") && HasGrant(role, request, now),
            "IntentCommandTrigger" => source.Loop && role == ActiveRole && request.Trigger == "input:" + trigger.Text("RequiredInput"),
            _ => false
        };
        return matches &&
            !route.Items("conditions").Any() && required.Text("type") == "ExecuteRouteWindow" &&
            source.Windows.Any(w => w.Number("startUs") == 0 && w.Number("endUs") >= source.Duration - 2 &&
                w.Field("data").Field("routewindow").Text("type") == "ExecuteRouteWindow" &&
                w.Field("data").Field("routewindow").Text("Tag") == required.Text("Tag"));
    }

    private void ExecuteEvent(int role, int code, WorldPartyActionIntent request, long now)
    {
        if (code == 30) { _skip.Add(role); return; }
        if (code != 10 || _slots.Length < 2 || role != ActiveRole || now - _lastSwitch < 200) return;
        var definition = request.Trigger.StartsWith("input:",StringComparison.Ordinal) ? request.Trigger[6..] : "";
        int direction = _catalog.Symbol(definition).Text("name") == "SwitchPre" ? -1 : 1;
        if (NextRole(role,direction) is not int incoming) return;
        LastSwitchDefense = SelectDefense?.Invoke(role,incoming);
        _members[role].PendingExit = LastSwitchDefense == null;
        if (LastSwitchDefense != null) PermitExitInterruption(role,request.SourceInstance,now);
        _members[role].ClearInput();
        _members[incoming].PendingExit = false;
        _members[incoming].ClearInput();
        _lastSwitch = now;
        ActiveRole = incoming;
        foreach (var symbol in _catalog.Data.Items("symbols"))
        {
            var name = symbol.Text("name");
            if (name == (LastSwitchDefense?.Signal ?? "SwitchIn")) GrantEvent(incoming, symbol.Text("guid"), now + 2500);
            if (LastSwitchDefense == null && name == "SwitchOut") GrantEvent(role, symbol.Text("guid"), now + 2500);
        }
    }
}
