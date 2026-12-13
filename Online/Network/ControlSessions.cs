using System.Diagnostics;
using System.Security.Cryptography;

namespace MServer.Online;

/// <summary>管理控制连接的身份。登录完成前连接可能已经退出。</summary>
internal sealed class ControlSessions
{
    public const uint TicketLifetimeSeconds = 30;

    private readonly object _gate = new();
    private readonly Dictionary<string, Session> _sessions = new();
    private readonly Dictionary<long, string> _activePlayers = new();
    private readonly Dictionary<string, Ticket> _tickets = new(StringComparer.Ordinal);

    internal sealed record Admission(string ConnectionId, Session Session, long PlayerId, int CharacterDefinitionId,
        IReadOnlyDictionary<int, int>? PartyLevels = null);
    private sealed record Ticket(string ConnectionId, Session Session, int CharacterDefinitionId, long IssuedAt,
        IReadOnlyDictionary<int, int>? PartyLevels);


    internal sealed class Session
    {
        public bool HelloAccepted { get; set; }
        public long PlayerId { get; set; }
        public string? PendingTicket { get; set; }
        public Admission? WorldAdmission { get; set; }
        public SemaphoreSlim RequestGate { get; } = new(1, 1);
    }

    public void Connect(string id)
    {
        lock (_gate)
            _sessions.Add(id, new Session());
    }

    public Session? Find(string id)
    {
        lock (_gate)
            return _sessions.GetValueOrDefault(id);
    }

    public bool TryBind(string id, Session expected, long playerId)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(id, out var current) || !ReferenceEquals(current, expected)
                || current.PlayerId != 0 || _activePlayers.ContainsKey(playerId))
                return false;

            current.PlayerId = playerId;
            _activePlayers.Add(playerId, id);
            return true;
        }
    }

    public bool TryIssueTicket(string connectionId, Session expected, int definitionId, out string token,
        IReadOnlyDictionary<int, int>? partyLevels = null,
        bool replaceWorld = false)
    {
        lock (_gate)
        {
            token = string.Empty;
            if (!_sessions.TryGetValue(connectionId, out var session) || !ReferenceEquals(session, expected) ||
                session.PlayerId == 0 || (session.WorldAdmission != null && !replaceWorld))
                return false;

            session.WorldAdmission = null;
            RemoveTicket(session);
            token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            _tickets.Add(token, new Ticket(connectionId, session, definitionId, Stopwatch.GetTimestamp(),
                partyLevels == null ? null : new Dictionary<int, int>(partyLevels)));
            session.PendingTicket = token;
            return true;
        }
    }

    public bool TryRedeemTicket(string token, out Admission? admission)
    {
        lock (_gate)
        {
            admission = null;
            if (token.Length != 48 || !_tickets.TryGetValue(token, out var entry))
                return false;

            RemoveTicket(entry.Session);
            if (Stopwatch.GetElapsedTime(entry.IssuedAt) >= TimeSpan.FromSeconds(TicketLifetimeSeconds) ||
                !_sessions.TryGetValue(entry.ConnectionId, out var current) || !ReferenceEquals(current, entry.Session) ||
                current.WorldAdmission != null)
                return false;

            admission = new Admission(entry.ConnectionId, current, current.PlayerId, entry.CharacterDefinitionId, entry.PartyLevels);
            current.WorldAdmission = admission;
            return true;
        }
    }

    public bool IsActive(Admission admission)
    {
        lock (_gate)
            return _sessions.TryGetValue(admission.ConnectionId, out var current) &&
                ReferenceEquals(current, admission.Session) && ReferenceEquals(current.WorldAdmission, admission);
    }

    public void ReleaseWorld(Admission admission)
    {
        lock (_gate)
        {
            if (ReferenceEquals(admission.Session.WorldAdmission, admission))
                admission.Session.WorldAdmission = null;
        }
    }

    private void RemoveTicket(Session session)
    {
        if (session.PendingTicket != null)
            _tickets.Remove(session.PendingTicket);
        session.PendingTicket = null;
    }

    public void Disconnect(string id)
    {
        lock (_gate)
        {
            if (!_sessions.Remove(id, out var session))
                return;
            RemoveTicket(session);
            if (session.PlayerId != 0)
                _activePlayers.Remove(session.PlayerId);
        }
    }
}
