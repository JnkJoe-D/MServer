using System.Numerics;

namespace MServer.Online;

internal enum ChainOutcome { Opened, Selected, Declined, Expired, Rejected }

// 角色定义 ID 在本队内唯一。窗口里只保留值，不延长已断开连接的队伍对象生命周期。
internal sealed record PartyChainWindow(ulong Id, long OwnerEntity, int OwnerRole, long EnemyEntity, ulong StunRound,
    ulong StartTick, ulong DeadlineTick, int ScalePermille, IReadOnlyList<int> Candidates,
    ulong SourceInstance, int SourceAction, string Clip, int Round, int Hit, int OffsetUs);

/// <summary>每个联机世界一只目标怪物。仅世界线程收集并按实际命中时点结算。</summary>
internal sealed class WorldChainAttack(PartyActionCatalog catalog, WorldEnemy enemy)
{
    private readonly record struct Strike(WorldPartyActor Party, int Role, ulong Instance, string Action,
        PartyHitTimeline.Sample Sample, int Offset, Vector2 Direction, int Order);

    private readonly List<Strike> _strikes = [];
    private readonly HashSet<(WorldPartyActor Party, int Role)> _changed = [];
    private (long Enemy, ulong Round) _used;
    internal PartyChainWindow? Window { get; private set; }
    internal event Action<PartyChainWindow, ChainOutcome, int>? Changed;

    internal void Queue(WorldPartyActor party, int role, ulong instance, string action,
        PartyHitTimeline.Sample sample, int offset, Vector2 direction) =>
        _strikes.Add(new(party, role, instance, action, sample, offset, direction, _strikes.Count));

    internal void Settle(ulong tick)
    {
        if (_strikes.Count == 0) return;
        // 普通命中也参与排序，避免后发生的失衡让较早的重击获得资格。
        _strikes.Sort(static (a, b) =>
        {
            int order = a.Offset.CompareTo(b.Offset);
            if (order == 0) order = a.Party.EntityId.CompareTo(b.Party.EntityId);
            return order != 0 ? order : a.Order.CompareTo(b.Order);
        });
        foreach (var hit in _strikes)
        {
            if (!enemy.Alive) break;
            int actionId = catalog.Action(hit.Action).Data.Number("id");
            float before = enemy.Hp;
            hit.Party.ApplyStrike(hit.Role, hit.Instance, actionId, hit.Sample, tick, hit.Offset, hit.Direction);
            _changed.Add((hit.Party, hit.Role));
            if (enemy.Hp < before && enemy.CanChain && hit.Sample.IsHeavyHit && Window == null &&
                _used != (enemy.EntityId, enemy.StunRound))
                TryOpen(hit, actionId, tick);
        }
        _strikes.Clear();
        foreach (var (party, role) in _changed) party.PublishResources(role);
        _changed.Clear();
    }

    private void TryOpen(Strike hit, int actionId, ulong tick)
    {
        var party = hit.Party;
        if (party.ActiveRole != hit.Role || !party.IsAlive(hit.Role) ||
            hit.Action == catalog.Definition(hit.Role).Data.Text("chainAttackActionGuid")) return;
        var candidates = party.ChainCandidates();
        if (candidates.Length == 0) return;

        // 当前世界每 tick 最多开一次。生成代次另以单调递增的怪物实体 ID 校验。
        Window = new(tick, party.EntityId, hit.Role, enemy.EntityId, enemy.StunRound,
            tick, tick + catalog.ChainWindowTicks, catalog.ChainEnemyScalePermille, Array.AsReadOnly(candidates),
            hit.Instance, actionId, hit.Sample.Clip, hit.Sample.Round, hit.Sample.Hit, hit.Offset);
        party.ClearChainInput();
        Changed?.Invoke(Window, ChainOutcome.Opened, 0);
    }

    // 只由世界在已验证的同一玩家重新入场时调用。不补时，不增加候选，不把死亡队员重新放入原窗口。
    internal void Rejoin(WorldPartyActor party, ulong tick)
    {
        if (Window is not { } window || tick >= window.DeadlineTick || party.ActiveRole != window.OwnerRole)
            return;
        var remaining = window.Candidates.Intersect(party.ChainCandidates()).ToArray();
        Window = window with { OwnerEntity = party.EntityId, Candidates = Array.AsReadOnly(remaining) };
        party.ClearChainInput();
    }

    internal void Expire(ulong tick)
    {
        if (Window is not { } window || tick < window.DeadlineTick) return;
        Window = null;
        Changed?.Invoke(window, ChainOutcome.Expired, 0);
    }

    // 空选择明确表示放弃。无效角色、早到或过期请求不会转成放弃。
    internal ChainOutcome Choose(WorldPartyActor party, ulong id, long target, int? role, ulong tick, long nowMs,
        IEnumerable<WorldPartyActor> parties)
    {
        if (Window is not { } window || window.Id != id || window.EnemyEntity != target ||
            party.EntityId != window.OwnerEntity || tick < window.StartTick || tick >= window.DeadlineTick)
            return ChainOutcome.Rejected;

        if (role is int chosen)
        {
            if (enemy.EntityId != target || !enemy.CanChain || enemy.StunRound != window.StunRound ||
                party.ActiveRole != window.OwnerRole || !window.Candidates.Contains(chosen) ||
                !party.TryStartChain(chosen, enemy.Describe(), tick, nowMs, parties)) return ChainOutcome.Rejected;
            // 仅成功发动连携技消耗本轮次数。超时、放弃和未通过准入都保留下一次重击机会。
            _used = (window.EnemyEntity, window.StunRound);
        }
        Window = null;
        var result = role.HasValue ? ChainOutcome.Selected : ChainOutcome.Declined;
        Changed?.Invoke(window, result, role ?? 0);
        if (role.HasValue) party.PublishChainSwitch(window.OwnerRole);
        return result;
    }
}
