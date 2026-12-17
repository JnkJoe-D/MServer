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

    private readonly Dictionary<(int Role,ulong Instance,string Key,int Index),int> _uses = [];
    private readonly PartySkillResources _resources;
    private readonly Dictionary<(int Role, int Attribute), ulong> _lastActionReward = [];
    private sealed class StrikeRewards
    {
        internal ulong Instance;
        internal readonly HashSet<(int Attribute, string Clip, int Round, int Hit)> Granted = [];
    }
    private readonly Dictionary<int, StrikeRewards> _strikeRewards = [];
    private readonly HashSet<int> _skip = [];
    // 与按键历史分开保存，切换角色不会清空连闪次数。
    private sealed class EvadeWindow
    {
        internal readonly int Limit;
        internal readonly long DurationMs;
        internal int Count;
        internal long ResetWorldMs;

        internal EvadeWindow(JsonElement config)
        {
            Limit = config.Number("LimitedTimes");
            DurationMs = (long)Math.Round(config.Real("CoolDown") * 1000);
        }

        internal bool Available(long now) => Limit <= 0 || now >= ResetWorldMs || Count < Limit;

        internal void Record(long now)
        {
            if (Limit <= 0 || DurationMs <= 0) return;
            Count = now >= ResetWorldMs ? 1 : Count + 1;
            ResetWorldMs = now + DurationMs;
        }
    }

    private readonly Dictionary<int, EvadeWindow> _evades = [];
    internal void WriteEvadeState(int role, WorldPartyActionState state)
    {
        var window = _evades[role];
        state.EvadeCount = window.Count;
        state.EvadeResetWorldMs = window.ResetWorldMs;
    }

    private long _lastSwitch = -1000;
    public int ActiveRole { get; private set; }
    internal IReadOnlyList<int> Roles => _slots;
    internal Func<int, int, WorldPartyThreatKey, ulong, PartySwitchDefense?>? SelectDefense;
    internal PartySwitchDefense? LastSwitchDefense { get; private set; }
    internal bool CanUseSkill(int role, string asset) =>
        _catalog.HasAction(asset) && _resources.CanCommit(role, _catalog.Action(asset).Data.Number("id"));

    internal PartyActionAuthority(PartyActionCatalog catalog, int active, IReadOnlyDictionary<int, int> levels)
    {
        _catalog = catalog;
        _slots = catalog.Data.GetProperty("teamSlots").EnumerateArray().Select(x => x.GetInt32())
            .Where(levels.ContainsKey).Distinct().ToArray();
        if (!_slots.Contains(active)) throw new InvalidDataException("入场角色未在发布队伍中。");
        ActiveRole = active;
        _resources = new(catalog, _slots, levels);
        foreach (var role in _slots)
        {
            var definition = catalog.Definition(role).Data;
            _evades.Add(role, new EvadeWindow(definition.Field("evadeConfig")));
            var config = definition.Field("inputConfig");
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
        uint sequence = 0, int? sampledUs = null, string? sourceGuid = null, long? worldTimeMs = null, int? counterAgeMs = null)
    {
        var symbol = _catalog.Symbol(guid);
        if (role != ActiveRole || phase > BaselinePhase || symbol.Text("type") != "InputDefinition") return;
        var facts = _members[role];
        var edge = facts.Observe(guid, phase, pressed, new Vector2(x,y), instance, nowMs,
            symbol.Text("name") == "Move", symbol.Number("valueKind") == 0, sequence, sampledUs);
        if (edge == null) return;
        // 成功事实只来自当前动作的服务端裁决。输入资格与执行复核共用按下时的年龄。
        if (facts.PerfectEvadeAt is long success && phase == 0 && symbol.Text("name") == "LightAttack")
        {
            long age = (worldTimeMs ?? nowMs) - success;
            if (age >= 0 && counterAgeMs != -1)
            {
                // 限制快照与传输延迟的补偿范围，不能通过上报旧年龄无限续窗。
                edge.CounterAgeMs = counterAgeMs is >= 0 && Math.Abs(age - counterAgeMs.Value) <= 100
                    ? counterAgeMs.Value : age;
            }
        }
        // 冷却中的按下不留作到期后的预输入。仍保留物理按键状态供长按路由使用。
        if (phase == 0 && symbol.Text("name") == "Evade" && !_evades[role].Available(worldTimeMs ?? nowMs))
        {
            facts.Consume(edge);
            return;
        }
        if (sourceGuid == null || sampledUs == null) return;
        var source = _catalog.Action(sourceGuid);
        if (facts.StartedAt == 0) facts.StartedAt = nowMs - sampledUs.Value / 1000;
        edge.EligibleRoutes = new(StringComparer.Ordinal);
        foreach (var route in EffectiveRoutes(source, facts.Previous))
        {
            var trigger = route.Field("trigger");
            if (trigger.Text("type") != "IntentCommandTrigger" || trigger.Text("RequiredInput") != guid ||
                trigger.Number("RequiredPhase") != phase || !PassesConditions(route, trigger, facts, nowMs, edge.CounterAgeMs)) continue;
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

    internal void SetTargetDistance(int role, double? distance, bool fresh)
    {
        _members[role].TargetDistance = distance;
        _members[role].TargetPositionFresh = fresh;
    }
    internal void ConfirmPerfectEvade(int role, long now) => _members[role].PerfectEvadeAt = now;

    internal void SetParryWeight(int role, int weight) => _members[role].ParryWeight = weight;
    internal void AdvanceResources(ulong ticks) => _resources.Advance(ticks);
    internal bool IsAlive(int role) => _resources.IsAlive(role);

    internal void ModifyResource(int role, int attribute, double amount) => _resources.Modify(role, attribute, amount);
    // 实例号按成员递增。按施放或按攻击段限制自身收益，两种策略都跨目标去重。
    internal void ApplyHitResource(int role, ulong instance, JsonElement effect, string clip, int round, int hit)
    {
        int attribute = effect.Number("AttrId");
        int policy = effect.Number("TriggerPolicy");
        if (policy == PartyHitTimeline.OncePerAction)
        {
            var key = (role, attribute);
            if (_lastActionReward.TryGetValue(key, out var last) && last >= instance) return;
            _lastActionReward[key] = instance;
        }
        else if (policy == PartyHitTimeline.OncePerStrike)
        {
            // 一次施放可有多个片段，每个检测轮次可有多次打击。练习靶和实战共用同一份记录。
            if (instance == 0 || string.IsNullOrEmpty(clip)) return;
            if (!_strikeRewards.TryGetValue(role, out var rewards))
                _strikeRewards[role] = rewards = new StrikeRewards();
            if (instance < rewards.Instance) return;
            if (instance != rewards.Instance)
            {
                rewards.Instance = instance;
                rewards.Granted.Clear();
            }
            if (!rewards.Granted.Add((attribute, clip, round, hit))) return;
        }
        ModifyResource(role, attribute, effect.Real("Value"));
    }

    internal double VoltageExcess(int role, int effect) => _resources.VoltageExcess(role, effect);
    internal PartyRoleStats Stats(int role) => _resources.Stats(role);
    internal IReadOnlyDictionary<int,double> Resources(int role) => _resources.Snapshot(role);
    internal bool ConsumeSkip(int role) => _skip.Remove(role);

    internal bool TryAccept(int role, string sourceGuid, int elapsedUs, WorldPartyActionIntent request, long nowMs,
        out int entryUs, long? inputClock = null, Action<string>? trace = null, long? worldTimeMs = null)
    {
        entryUs = 0;
        if (!_members.TryGetValue(role, out var facts) || !_catalog.HasAction(sourceGuid) ||
            request.TargetGuid.Length != 0 && !_catalog.HasAction(request.TargetGuid)) return false;
        long decisionTime = inputClock ?? nowMs;
        if (facts.StartedAt == 0) facts.StartedAt = decisionTime - elapsedUs / 1000;
        facts.Tick(decisionTime);
        var source = _catalog.Action(sourceGuid);
        var target = request.TargetGuid;
        int phase = request.SourcePhaseUs;
        // 连携入口只接受世界线程验证通过的窗口选择，普通客户端路由不能直达。
        if (target.Length != 0 && target == _catalog.Definition(role).Data.Text("chainAttackActionGuid")) return false;
        if (request.Trigger == "return-root") return false;
        if (request.Trigger == "complete")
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
            // 按实际输入阶段区分普通闪避、长按巡游和系统切人。冷却不使用客户端报告的相位。
            bool evade = inputEvent && request.Phase == 0 && target.Length != 0 &&
                _catalog.Symbol(request.Trigger[6..]).Text("name") == "Evade";
            long worldNow = worldTimeMs ?? nowMs;
            if (evade && !_evades[role].Available(worldNow)) return false;
            if (role != ActiveRole && !facts.PendingExit && !HasGrant(role, request, nowMs)) return false;
            int priority = int.MinValue;
            JsonElement winner = default;
            PartyActionInputFacts.Edge? captured = null;
            string requestedRouteStatus = "not-effective";
            foreach (var route in EffectiveRoutes(source, facts.Previous))
            {
                var trigger = route.Field("trigger");
                bool tracedRoute = trace != null && RouteKey(route) == request.RouteKey;
                if (tracedRoute) requestedRouteStatus = "trigger";
                if (!TriggerMatches(role, trigger, request, facts, nowMs, decisionTime, source.Loop)) continue;
                var matching = inputEvent ? facts.Edges(request.Trigger[6..],request.Phase,request.SourceInstance) : [];
                if (tracedRoute) requestedRouteStatus = "no-matching-input-or-window";
                bool window = false;
                PartyActionInputFacts.Edge? edge = null;
                if (inputEvent)
                {
                    foreach (var candidate in matching)
                    {
                        if (request.InputSequence != 0 && candidate.Sequence != request.InputSequence) continue;
                        if (tracedRoute) requestedRouteStatus = "ineligible-at-input";
                        if (candidate.EligibleRoutes != null && !candidate.EligibleRoutes.Contains(RouteKey(route))) continue;
                        if (tracedRoute) requestedRouteStatus = "execution-window";
                        if (!MatchesWindow(source, trigger, phase, candidate, decisionTime)) continue;
                        edge = candidate;
                        window = true;
                        break;
                    }
                }
                else window = MatchesWindow(source, trigger, phase, null, nowMs);
                if (!window) continue;
                if (tracedRoute) requestedRouteStatus = "conditions";
                if (!PassesConditions(route, trigger, facts, decisionTime, edge?.CounterAgeMs ?? -1)) continue;
                if (tracedRoute) requestedRouteStatus = "targets-unavailable";
                var targets = Targets(role, request.SourceInstance, route).ToArray();
                if (targets.Length == 0) continue;
                var action = targets.FirstOrDefault(p => p.Data.Text("type") == "ActionRouteTarget").Data.Text("Action");
                if (request.Trigger == "direct" && action != target) continue;
                if (tracedRoute) requestedRouteStatus = "commit";
                if (!CanCommit(role, route, action)) continue;
                if (tracedRoute) requestedRouteStatus = "eligible";
                int p = route.Number("priority");
                if (winner.ValueKind != JsonValueKind.Undefined && p <= priority) continue;
                winner = route; captured = edge; priority = p;
            }
            if (winner.ValueKind != JsonValueKind.Object || RouteKey(winner) != request.RouteKey)
            {
                trace?.Invoke($"route-lost requestedStatus={requestedRouteStatus} winner={(winner.ValueKind == JsonValueKind.Object ? RouteKey(winner) : "-")} serverPhaseUs={elapsedUs} decisionMs={decisionTime}");
                return false;
            }
            var selected = Targets(role, request.SourceInstance, winner).ToArray();
            string selectedAction = selected.FirstOrDefault(p => p.Data.Text("type") == "ActionRouteTarget").Data.Text("Action");
            if (selectedAction != target)
            {
                trace?.Invoke($"route-target-mismatch expected={selectedAction} requested={target}");
                return false;
            }
            // 队伍切人单独验证已采集的输入边沿，不重算客户端动作窗口的胜出路由。
            if (selected.Any(item => item.Data.Text("type") == "EventRouteTarget" &&
                item.Data.Number("RouteExecuteEvent") == 10)) return false;
            facts.Consume(captured);
            if (request.Trigger.StartsWith("event:", StringComparison.Ordinal))
                facts.ConsumeRelease(_catalog.Symbol(request.Trigger[6..]).Text("name"));
            if (request.Trigger.StartsWith("event:",StringComparison.Ordinal) || request.Trigger == "direct")
                _grants.Remove((role, GrantKey(request)));
            foreach (var commit in winner.Items("commits"))
                if (selectedAction.Length != 0) _resources.Commit(role, _catalog.Action(selectedAction).Data.Number("id"));
            if (evade) _evades[role].Record(worldNow);
            foreach (var item in selected)
            {
                var key = (role, request.SourceInstance, request.RouteKey, item.Index);
                _uses[key] = _uses.GetValueOrDefault(key) + 1;
                if (item.Data.Text("type") != "EventRouteTarget") continue;
                int code = item.Data.Number("RouteExecuteEvent");

                if (code == 30) _skip.Add(role);
            }
        }
        if (target.Length != 0)
        {
            entryUs = Math.Max(0, source.Transitions.GetValueOrDefault(target).Number("entryUs", 0));
            RecordActionStart(role, sourceGuid, target, decisionTime);
        }
        return true;
    }

    // 由服务器已确认的接刀契约调用，使用正式支援技能的费用表。
    // 队伍自己触发配置好的切入 / 退场事件，复用普通路由的窗口、条件和费用裁决。
    internal bool TryStartSwitchAction(int role, string source, ulong instance, int phase, string eventGuid,
        long nowMs, out string target, out int entryUs)
    {
        target = "";
        entryUs = 0;
        string trigger = "event:" + eventGuid;
        if (!_grants.TryGetValue((role, trigger), out long expires) || nowMs > expires) return false;
        foreach (var route in EffectiveRoutes(_catalog.Action(source), _members[role].Previous)
            .Where(r => r.Field("trigger").Text("EventType") == eventGuid)
            .OrderByDescending(r => r.Number("priority")))
        {
            string action = Targets(role, instance, route).FirstOrDefault(t => t.Data.Text("type") == "ActionRouteTarget")
                .Data.Text("Action");
            if (action.Length == 0 || !TryAccept(role, source, phase, new WorldPartyActionIntent
                {
                    Role = role, SourceInstance = instance, SourcePhaseUs = phase,
                    Trigger = trigger, RouteKey = RouteKey(route), TargetGuid = action
                }, nowMs, out entryUs)) continue;
            target = action;
            return true;
        }
        return false;
    }

    // 合轴允许后台攻击自动续段，只有普通切人才授予切出事件。
    internal void AllowAttackExit(int role, string switchOut, long expiresAt, bool hideOnExit)
    {
        _members[role].PendingExit = true;
        if (!hideOnExit) GrantEvent(role, switchOut, expiresAt);
    }

    internal void ExtendAttackExit(int role, string switchOut, long delayMs)
    {
        var key = (role, "event:" + switchOut);
        if (_grants.TryGetValue(key, out long expires)) _grants[key] = expires + delayMs;
    }

    internal void FinishExit(int role, string switchOut)
    {
        _members[role].PendingExit = false;
        _grants.Remove((role, "event:" + switchOut));
    }

    internal bool TryStartParryAction(int role, string source, string target, long now)
    {
        if (!CanUseSkill(role, target)) return false;
        _resources.Commit(role, _catalog.Action(target).Data.Number("id"));
        RecordActionStart(role, source, target, now);
        return true;
    }

    internal void RecordActionStart(int role, string source, string target, long now)
    {
        var facts = _members[role];
        _skip.Remove(role);
        facts.PerfectEvadeAt = null;
        facts.Previous = source;
        facts.StartedAt = now;
        foreach (var key in _uses.Keys.Where(k => k.Role == role).ToArray()) _uses.Remove(key);
        if (target == _catalog.Root(role) && role != ActiveRole) facts.PendingExit = false;
    }

    private IEnumerable<JsonElement> EffectiveRoutes(PartyActionCatalog.ActionAsset current, string previousGuid)
    {
        int mode = current.Data.Number("inheritMode");
        if (mode == 0 || previousGuid.Length == 0) return current.Routes;
        var inherited = _catalog.Action(previousGuid).Routes.Where(r => !r.Items("targets").Any(t => t.Text("Action") == current.Guid));
        return mode switch { 10 => inherited.Concat(current.Routes), 20 => current.Routes.Concat(inherited), 30 => inherited,
            _ => throw new InvalidDataException("无效的路由继承方式。") };
    }

    private static bool PassesConditions(JsonElement route, JsonElement trigger, PartyActionInputFacts facts, long now, long counterAgeMs = -1) =>
        PartyRouteConditions.AllOrAny(trigger.Items("InputConditions"), trigger.Number("ConditionCombine"),
            c => PartyRouteConditions.Evaluate(c, facts, now, counterAgeMs), true) &&
        PartyRouteConditions.AllOrAny(route.Items("conditions"), route.Number("combination"),
            c => PartyRouteConditions.Evaluate(c, facts, now, counterAgeMs), true);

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

    private bool TriggerMatches(int role, JsonElement trigger, WorldPartyActionIntent request,
        PartyActionInputFacts facts, long now, long decisionTime, bool loop)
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
                return role == ActiveRole && facts.MatchesRelease(_catalog.Symbol(evt).Text("name"),
                    decisionTime, loop ? request.SourceInstance : null);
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

    internal bool TryAcceptPartySwitch(int role, string input, WorldPartyThreatKey? warning, ulong pressedTick, long now,
        bool quickAid = false)
    {
        int direction = _catalog.Symbol(input).Text("name") == "SwitchPre" ? -1 : 1;
        if (role != ActiveRole || (!quickAid && now - _lastSwitch < 200) || NextRole(role, direction) is not int incoming)
            return false;
        var defense = warning == null ? null : SelectDefense?.Invoke(role, incoming, warning, pressedTick);
        SwitchMember(role, incoming, defense, now, quickAid);
        return true;
    }

    internal void ClearChainInput()
    {
        _members[ActiveRole].ClearInput();
        _skip.Remove(ActiveRole);
    }

    internal bool TryCommitChain(int incoming, string source, string action, long now)
    {
        if (incoming == ActiveRole || !_members.ContainsKey(incoming) || !IsAlive(ActiveRole) || !IsAlive(incoming) ||
            action.Length == 0 || action != _catalog.Definition(incoming).Data.Text("chainAttackActionGuid") ||
            !CanUseSkill(incoming, action)) return false;

        _resources.Commit(incoming, _catalog.Action(action).Data.Number("id"));
        SwitchMember(ActiveRole, incoming, null, now, directEntry: true);
        RecordActionStart(incoming, source, action, now);
        return true;
    }

    private void SwitchMember(int role, int incoming, PartySwitchDefense? defense, long now, bool directEntry)
    {
        LastSwitchDefense = defense;
        _members[role].PendingExit = defense == null && !directEntry;
        _members[role].ClearInput();
        _members[incoming].PendingExit = false;
        _members[incoming].ClearInput();
        _lastSwitch = now;
        ActiveRole = incoming;
        if (directEntry) return;
        foreach (var symbol in _catalog.Data.Items("symbols"))
        {
            var name = symbol.Text("name");
            if (name != "ParryAidStart" && name == (LastSwitchDefense?.Signal ?? "SwitchIn"))
                GrantEvent(incoming, symbol.Text("guid"), now + 2500);
            if (LastSwitchDefense == null && name == "SwitchOut") GrantEvent(role, symbol.Text("guid"), now + 2500);
        }
    }
}
