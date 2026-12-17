using System.Diagnostics;
using System.Numerics;
using Game.Online.Protocol;
using GameServer.Network;
using Google.Protobuf;
using kcp2k;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MServer.Online;

internal sealed class WorldHost : BackgroundService
{
    private const int MaxPeers = 16;
    private const int JoinTimeoutMs = 5000;
    private const int StepMs = 1000 / WorldSettings.TickRate;

    private readonly ControlSessions _sessions;
    private readonly WorldSettings _settings;
    private readonly ILogger<WorldHost> _logger;
    private readonly Stopwatch _clock = new();
    private readonly bool _traceParry = Environment.GetEnvironmentVariable("MSERVER_ONLINE_PARRY_TRACE") == "1";
    private readonly LoopbackKcpServer _transport;
    private readonly WorldSimulation _world;
    private readonly Dictionary<int, long> _pending = new();
    private readonly List<int> _closing = new();

    public WorldHost(ControlSessions sessions, WorldSettings settings, ILogger<WorldHost> logger)
    {
        _sessions = sessions;
        _settings = settings;
        _logger = logger;
        _world = new WorldSimulation(settings.Actions, settings.PartyActions, settings.PartyPlayerMaxSpeed);
        _world.EnemyJoined += info => Broadcast(MessageId.WorldActorJoined, info, KcpChannel.Reliable);
        _world.EnemyLeft += id => Broadcast(MessageId.WorldActorLeft, new WorldActorLeft { EntityId = id }, KcpChannel.Reliable);
        _world.EnemyAction += state => Broadcast(MessageId.WorldPartyActionState, state, KcpChannel.Reliable);
        _world.CombatHit += BroadcastHit;
        _world.PartyHit += BroadcastHit;
        _world.ChainChanged += NotifyChainOwner;
        _transport = new LoopbackKcpServer(OnConnected, OnData, OnDisconnected,
            (peer, error, _) => logger.LogDebug("KCP 连接状态。Peer={Peer} Error={Error}", peer, error),
            new KcpConfig(DualMode: false, Mtu: WorldSettings.Mtu, Interval: 10, FastResend: 2));
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _transport.Start(_settings.Port);
        _clock.Start();
        _logger.LogInformation("世界服务监听 {Host}:{Port}/UDP，模拟频率 {TickRate} Hz，地图版本 {Revision}。",
            WorldSettings.Host, _settings.Port, WorldSettings.TickRate, _settings.MapRevision);
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
        var nextStep = _clock.ElapsedMilliseconds + StepMs;
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                var now = _clock.ElapsedMilliseconds;
                DropInactivePeers(now);
                _transport.TickIncoming();
                DropInactivePeers(now);

                var steps = 0;
                while (now >= nextStep && steps < 4)
                {
                    _world.Step(now);
                    nextStep += StepMs;
                    steps++;
                }
                if (now >= nextStep)
                {
                    _logger.LogWarning("世界 Tick 落后，丢弃积压步长。LateMs={LateMs}", now - nextStep);
                    nextStep = now + StepMs;
                }
                if (steps > 0 && _world.Count > 0)
                    Broadcast(MessageId.WorldSnapshot, _world.Snapshot(), KcpChannel.Unreliable);

                _transport.TickOutgoing();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            foreach (var entry in _world.Actors)
                _sessions.ReleaseWorld(entry.Value.Admission);
            _transport.Stop();
        }
    }

    private void OnConnected(int peer)
    {
        if (_pending.Count + _world.Count >= MaxPeers)
        {
            _transport.Disconnect(peer);
            return;
        }
        _pending.Add(peer, _clock.ElapsedMilliseconds + JoinTimeoutMs);
    }

    private void OnData(int peer, ArraySegment<byte> data, KcpChannel channel)
    {
        var frame = data.AsSpan();
        if (frame.Length > 256 || !PacketFrames.TryReadHeader(frame, out var id, out var request))
            return;

        try
        {
            var payload = frame[GamePackage.HeaderSize..];
            if ((MessageId)id == MessageId.JoinWorld && channel == KcpChannel.Reliable && request != 0)
                Join(peer, request, WorldJoinRequest.Parser.ParseFrom(payload));
            else if (_world.FindActor(peer) is { Party: { } party } actor && request == 0)
            {
                if (!_sessions.IsActive(actor.Admission)) return;
                switch ((MessageId)id)
                {
                    case MessageId.WorldChainChoice when channel == KcpChannel.Reliable:
                        HandleChainChoice(peer, actor.EntityId, WorldChainChoice.Parser.ParseFrom(payload));
                        break;
                    case MessageId.WorldPartyInput when channel == KcpChannel.Reliable:
                        party.Input(WorldPartyInput.Parser.ParseFrom(payload), _clock.ElapsedMilliseconds, _world.Tick);
                        break;
                    case MessageId.WorldPartyPoseSample when channel == KcpChannel.Unreliable:
                        party.ApplyPose(WorldPartyPoseSample.Parser.ParseFrom(payload), _world.Tick);
                        break;
                    case MessageId.WorldPartyActionIntent when channel == KcpChannel.Reliable:
                        int activeBefore = party.ActiveRole;
                        var intent = WorldPartyActionIntent.Parser.ParseFrom(payload);
                        var result = party.Accept(intent, _world.Tick, _clock.ElapsedMilliseconds);
                        if (result.Rejected)
                        {
                            _logger.LogDebug("Party route rejected. Role={Role} Route={Route} Input={Input} SourceUs={Phase} Instance={Instance}/{Confirmed} Pose={X},{Z} ConfirmedPose={WorldX},{WorldZ}",
                                intent.Role, intent.RouteKey, intent.InputSequence, intent.SourcePhaseUs, intent.SourceInstance,
                                result.Instance, intent.SourcePose?.X, intent.SourcePose?.Z, result.Pose.X, result.Pose.Z);
                            Send(peer, MessageId.WorldPartyActionState, 0, result);
                        }
                        else
                        {
                            if (activeBefore != party.ActiveRole && result.Role != party.ActiveRole)
                                result.SwitchIncoming = party.DescribeSwitchIncoming(result.Sequence);
                            Broadcast(MessageId.WorldPartyActionState, result, KcpChannel.Reliable);
                        }
                        break;
                }
            }
            else if ((MessageId)id == MessageId.MoveInput && channel == KcpChannel.Unreliable)
                _world.Submit(peer, WorldMoveInput.Parser.ParseFrom(payload), _clock.ElapsedMilliseconds);
            else if ((MessageId)id == MessageId.WorldActionInput && channel == KcpChannel.Reliable && request == 0)
                RelayAction(peer, WorldActionInput.Parser.ParseFrom(payload));
            else if ((MessageId)id == MessageId.WorldStrikeInput && channel == KcpChannel.Reliable && request == 0)
                _world.SubmitStrike(peer, WorldStrikeInput.Parser.ParseFrom(payload), _clock.ElapsedMilliseconds);
            else if ((MessageId)id == MessageId.WorldEvadeInput && channel == KcpChannel.Reliable && request == 0)
                _world.SubmitEvade(peer, WorldEvadeInput.Parser.ParseFrom(payload), _clock.ElapsedMilliseconds);
            else if ((MessageId)id == MessageId.WorldMoveEdge && channel == KcpChannel.Reliable && request == 0)
                SubmitMoveEdge(peer, WorldMoveEdge.Parser.ParseFrom(payload));
            else if ((MessageId)id == MessageId.WorldMoveDirection && channel == KcpChannel.Unreliable && request == 0)
            {
                var sample = WorldMoveDirection.Parser.ParseFrom(payload);
                _world.SubmitActionMove(peer, new WorldMoveIntent(WorldMoveIntentKind.Direction,
                    sample.Generation, sample.SampleSequence, sample.MoveX, sample.MoveZ,
                    sample.HasRawX && sample.HasRawZ ? new Vector2(sample.RawX, sample.RawZ) : null), _clock.ElapsedMilliseconds);
            }
        }
        catch (InvalidProtocolBufferException)
        {
            _logger.LogDebug("忽略无效的世界消息。Peer={Peer} Message={Message}", peer, id);
        }
    }

    private void SubmitMoveEdge(int peer, WorldMoveEdge edge)
    {
        var kind = edge.Pressed ? WorldMoveIntentKind.Start : WorldMoveIntentKind.Release;
        if (edge.SemanticPhase != 0)
        {
            if (_settings.MapRevision != WorldSettings.CharacterMapRevision || !edge.Pressed)
                return;

            switch (edge.SemanticPhase)
            {
                case 1: kind = WorldMoveIntentKind.Performed; break;
                case 2: kind = WorldMoveIntentKind.Held; break;
                default: return;
            }
        }

        _world.SubmitActionMove(peer, new WorldMoveIntent(kind, edge.Generation, 0, edge.MoveX, edge.MoveZ,
            edge.HasRawX && edge.HasRawZ ? new Vector2(edge.RawX, edge.RawZ) : null), _clock.ElapsedMilliseconds);
    }

    private void Join(int peer, uint request, WorldJoinRequest join)
    {
        if (_world.Contains(peer))
        {
            Send(peer, MessageId.JoinWorld, request, new WorldJoinReply { Code = OnlineCode.SessionAlreadyActive });
            return;
        }

        if (!_pending.TryGetValue(peer, out var deadline) || _clock.ElapsedMilliseconds >= deadline)
            return;

        // 取票已使同一控制连接的旧准入失效。先释放旧实体，再计算容量和广播入场。
        DropInactivePeers(_clock.ElapsedMilliseconds);
        if (_world.Count >= WorldSettings.PlayerLimit)
        {
            Send(peer, MessageId.JoinWorld, request, new WorldJoinReply { Code = OnlineCode.WorldFull });
            return;
        }

        var compatibility = _settings.CheckCompatibility(join.Compatibility);
        if (compatibility != OnlineCode.Ok)
        {
            Send(peer, MessageId.JoinWorld, request, new WorldJoinReply { Code = compatibility });
            return;
        }

        if (!_sessions.TryRedeemTicket(join.Ticket, out var admission) || admission == null)
        {
            Send(peer, MessageId.JoinWorld, request, new WorldJoinReply { Code = OnlineCode.InvalidWorldTicket });
            return;
        }

        if (!_settings.SupportsCharacter(admission.CharacterDefinitionId))
        {
            _sessions.ReleaseWorld(admission);
            Send(peer, MessageId.JoinWorld, request, new WorldJoinReply { Code = OnlineCode.WorldCharacterUnsupported });
            return;
        }

        _pending.Remove(peer);
        var actor = _world.Spawn(peer, admission);
        if (actor.Party != null)
        {
            actor.Party.ResourcesChanged += state => Send(peer, MessageId.WorldPartyActionState, 0, state);
            actor.Party.ActionChanged += state => Broadcast(MessageId.WorldPartyActionState, state, KcpChannel.Reliable);
            if (_traceParry)
                actor.Party.ParryTrace = detail => _logger.LogInformation("[ParryTrace] Entity={Entity} {Detail}", actor.EntityId, detail);
            if (_logger.IsEnabled(LogLevel.Trace))
                actor.Party.InheritedRouteRejected = detail =>
                    _logger.LogWarning("Inherited route rejected. Entity={Entity} {Detail}", actor.EntityId, detail);
                actor.Party.PoseTrace = detail => _logger.LogTrace("Party displacement rejected. {Detail}", detail);
        }
        if (actor.Action != null)
            actor.Action.ActionStarted += state => Broadcast(MessageId.WorldActionStarted, new WorldActionStarted
            {
                EntityId = actor.EntityId,
                Action = WorldSimulation.DescribeAction(state, state.StartedTick, state.StartOffsetUs)
            }, KcpChannel.Reliable);

        var reply = new WorldJoinReply
        {
            Code = OnlineCode.Ok, EntityId = actor.EntityId, Tick = _world.Tick, CombatTarget = _world.DescribeCombatTarget()
        };
        if (actor.Party != null) reply.PartyRoles.AddRange(actor.Party.Roles);
        if (_world.ChainWindow is { } window)
            reply.Chain = OwnerMessage(actor.EntityId, window, ChainOutcome.Opened, 0);
        reply.Actors.AddRange(_world.Actors.Select(pair => _world.Describe(pair.Value)));
        reply.Actors.AddRange(_world.DescribeEnemies());
        Send(peer, MessageId.JoinWorld, request, reply);

        Broadcast(MessageId.WorldActorJoined, _world.Describe(actor), KcpChannel.Reliable, skipPeer: peer);
        _logger.LogInformation("玩家进入地图。Player={Player} Entity={Entity}", admission.PlayerId, actor.EntityId);
    }

    internal static WorldChainState? OwnerMessage(long entity, PartyChainWindow window, ChainOutcome outcome, int role)
    {
        if (entity != window.OwnerEntity) return null;
        var state = new WorldChainState
        {
            WindowId = window.Id, EnemyEntity = window.EnemyEntity, OwnerEntity = window.OwnerEntity,
            StartTick = window.StartTick, DeadlineTick = window.DeadlineTick, SelectedRole = role,
            Status = outcome switch
            {
                ChainOutcome.Opened => ChainStatus.Opened,
                ChainOutcome.Selected => ChainStatus.Selected,
                ChainOutcome.Declined => ChainStatus.Declined,
                ChainOutcome.Expired => ChainStatus.Expired,
                _ => ChainStatus.Rejected
            }
        };
        if (outcome == ChainOutcome.Opened) state.Candidates.AddRange(window.Candidates);
        return state;
    }

    private void NotifyChainOwner(PartyChainWindow window, ChainOutcome outcome, int role)
    {
        foreach (var (peer, actor) in _world.Actors)
        {
            var message = OwnerMessage(actor.EntityId, window, outcome, role);
            if (message == null || !_sessions.IsActive(actor.Admission)) continue;
            Send(peer, MessageId.WorldChainState, 0, message);
            break;
        }
    }

    private void HandleChainChoice(int peer, long entity, WorldChainChoice choice)
    {
        // 未设置 decision、显式 false 和非法角色均拒绝，不能隐式放弃。
        bool select = choice.DecisionCase == WorldChainChoice.DecisionOneofCase.Role && choice.Role > 0;
        if ((select || choice.Decline) && _world.ChooseChain(peer, choice.WindowId, choice.EnemyEntity,
                select ? choice.Role : null, _clock.ElapsedMilliseconds) != ChainOutcome.Rejected) return;
        Send(peer, MessageId.WorldChainState, 0, new WorldChainState
        {
            WindowId = choice.WindowId, EnemyEntity = choice.EnemyEntity,
            OwnerEntity = entity, Status = ChainStatus.Rejected
        });
    }

    private void BroadcastHit(WorldCombatHit hit)
    {
        _logger.LogInformation("权威命中 Attacker={Attacker} Instance={Instance} Clip={Clip} Tick={Tick}+{OffsetUs} Target={Target} HP={HP}",
            hit.AttackerEntityId, hit.ActionInstance, hit.ClipId, hit.Tick, hit.OffsetUs, hit.TargetEntityId, hit.RemainingHp);
        Broadcast(MessageId.WorldCombatHit, hit, KcpChannel.Reliable);
    }

    private void RelayAction(int peer, WorldActionInput input)
    {
        var action = _world.AcceptAction(peer, input.ActionId, _clock.ElapsedMilliseconds);
        if (action != null)
            Broadcast(MessageId.WorldActorAction, action, KcpChannel.Reliable, skipPeer: peer);
    }

    private void DropInactivePeers(long now)
    {
        _closing.Clear();
        foreach (var (peer, deadline) in _pending)
            if (now >= deadline)
                _closing.Add(peer);
        foreach (var (peer, actor) in _world.Actors)
            if (!_sessions.IsActive(actor.Admission))
                _closing.Add(peer);
        foreach (var peer in _closing)
            _transport.Disconnect(peer);
    }

    private void OnDisconnected(int peer)
    {
        _pending.Remove(peer);
        if (!_world.TryRemove(peer, out var actor) || actor == null)
            return;
        _sessions.ReleaseWorld(actor.Admission);
        Broadcast(MessageId.WorldActorLeft, new WorldActorLeft { EntityId = actor.EntityId }, KcpChannel.Reliable);
        _logger.LogInformation("玩家离开地图。Entity={Entity}", actor.EntityId);
    }

    private void Send(int peer, MessageId id, uint request, IMessage message) =>
        _transport.Send(peer, new ArraySegment<byte>(PacketFrames.Encode((ushort)id, request, message)), KcpChannel.Reliable);

    private void Broadcast(MessageId id, IMessage message, KcpChannel channel, int? skipPeer = null)
    {
        var frame = new ArraySegment<byte>(PacketFrames.Encode((ushort)id, 0, message));
        if (channel == KcpChannel.Unreliable && frame.Count > KcpPeer.UnreliableMaxMessageSize(WorldSettings.Mtu))
        {
            _logger.LogError("位姿快照超过 KCP 数据报预算。Bytes={Bytes}", frame.Count);
            return;
        }

        foreach (var (peer, _) in _world.Actors)
            if (peer != skipPeer)
                _transport.Send(peer, frame, channel);
    }
}
