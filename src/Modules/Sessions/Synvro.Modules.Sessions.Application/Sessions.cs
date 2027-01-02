using System.Security.Cryptography;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.Sessions.Contracts;

namespace Synvro.Modules.Sessions.Application;

/// <summary>
/// The idle timeout, 1 hour *(proposed)*. The absolute lifetime is each organization's (<see cref="IOrganizationSessionPolicy"/>); an idle timeout per organization, the concurrent-session
/// limit and remember-me of FR-SES-002 are not built.
/// </summary>
public sealed record SessionPolicy(TimeSpan IdleTimeout)
{
    public SessionPolicy()
        : this(TimeSpan.FromHours(1))
    {
    }
}

public sealed record SessionRecord(
    Guid Id,
    Guid UserId,
    byte[] TokenHash,
    DateTimeOffset CreatedAt,
    DateTimeOffset AuthTime,
    DateTimeOffset LastSeenAt,
    DateTimeOffset AbsoluteExpiresAt,
    IReadOnlyList<string> Amr,
    DateTimeOffset? RevokedAt,
    DateTimeOffset? SignedOutBefore = null)
{
    /// <summary>The device the session was created on (FR-SES-008).</summary>
    public Guid? DeviceId { get; init; }

    public bool Unusual { get; init; }

    /// <summary>Read with the session, from the device policy and the device's state: it may not be used (FR-SES-007, FR-SES-008).</summary>
    public bool DeviceBlocked { get; init; }
}

/// <summary>Who ends a session: whoever presented its token (logout, replacement at a new sign-in), or the system on another's behalf.</summary>
public enum SessionEnd
{
    ByHolder,
    BySystem,

    /// <summary>Ended by the system to make room under the organization's concurrent-session limit (FR-SES-002, AS-SES-03).</summary>
    ByConcurrentLimit,
}

/// <summary>Persistence port. Every call is scoped to one organization (row-level security in the implementation).</summary>
public interface ISessionStore
{
    Task AddAsync(Guid organizationId, SessionRecord record, CancellationToken cancellationToken);

    Task<SessionRecord?> FindByHashAsync(Guid organizationId, byte[] tokenHash, CancellationToken cancellationToken);

    Task<SessionRecord?> FindByIdAsync(Guid organizationId, Guid sessionId, CancellationToken cancellationToken);

    Task MarkUnusualAsync(Guid organizationId, Guid sessionId, CancellationToken cancellationToken) => Task.CompletedTask;

    Task TouchAsync(Guid organizationId, Guid sessionId, DateTimeOffset now, CancellationToken cancellationToken);

    Task<bool> RevokeAsync(Guid organizationId, Guid sessionId, SessionEnd how, DateTimeOffset now, CancellationToken cancellationToken);

    Task<int> RevokeAllForUserAsync(Guid organizationId, Guid userId, DateTimeOffset now, CancellationToken cancellationToken);

    Task<int> RevokeOthersForUserAsync(Guid organizationId, Guid userId, Guid keepSessionId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>The user's sessions that are not ended and not past their end of life, newest first. Idle expiry is judged by the caller.</summary>
    Task<IReadOnlyList<SessionRecord>> ListOpenForUserAsync(Guid organizationId, Guid userId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// The user's sessions that are not ended, were used after <paramref name="seenAfter"/>, created after <paramref name="createdAfter"/> and not past their end of life at
    /// <paramref name="now"/>, with ids below <paramref name="beforeId"/> when given, highest id first.
    /// </summary>
    Task<IReadOnlyList<SessionRecord>> ListLivePageAsync(Guid organizationId, Guid userId, DateTimeOffset now, DateTimeOffset seenAfter, DateTimeOffset createdAfter, Guid? beforeId, int limit, CancellationToken cancellationToken);

    /// <summary>Sets the organization's sign-out time to <paramref name="now"/> (never earlier than it was) and ends every open session, in one transaction. Returns how many were open. Not audited per session: the command is.</summary>
    Task<int> SignOutAllAsync(Guid organizationId, DateTimeOffset now, CancellationToken cancellationToken);

    Task<DateTimeOffset?> SignedOutBeforeAsync(Guid organizationId, CancellationToken cancellationToken);

    /// <summary>False when the session is unknown or ended.</summary>
    Task<bool> ReplaceTokenHashAsync(Guid organizationId, Guid sessionId, byte[] tokenHash, CancellationToken cancellationToken);
}

public sealed class SessionService(ISessionStore store, TimeProvider time, SessionPolicy policy, IOrganizationSessionPolicy lifetimes) : ISessionService, ISessionRotation, IAccountSessions, IUserSessionAdministration, IOrganizationSessionSignOut
{
    private static readonly TimeSpan TouchInterval = TimeSpan.FromMinutes(1);

    /// <summary>The organization's idle timeout, or the host's default when it chose none (FR-SES-002). Read at every judgement, so a change applies at once to open sessions.</summary>
    private async Task<TimeSpan> IdleTimeoutAsync(Guid organizationId, CancellationToken cancellationToken) =>
        await lifetimes.IdleTimeoutAsync(organizationId, cancellationToken) ?? policy.IdleTimeout;

    public async Task<SessionAdmission> AdmitAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        if (await lifetimes.ConcurrentLimitAsync(organizationId, cancellationToken) is not { } limit)
        {
            return SessionAdmission.Open;
        }

        var now = time.GetUtcNow();
        var live = new List<SessionRecord>();
        foreach (var record in await store.ListOpenForUserAsync(organizationId, userId, now, cancellationToken))
        {
            if (await IsLiveAsync(organizationId, record, now, cancellationToken))
            {
                live.Add(record);
            }
        }

        // One more is coming, so room is made for it: at most Max - 1 may stay.
        var excess = live.Count - (limit.Max - 1);
        if (excess <= 0)
        {
            return SessionAdmission.Open;
        }

        if (limit.Strategy == ConcurrentSessionStrategy.Block)
        {
            return new SessionAdmission(false, []);
        }

        var ended = new List<Guid>();
        foreach (var record in live.OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).Take(excess))
        {
            if (await store.RevokeAsync(organizationId, record.Id, SessionEnd.ByConcurrentLimit, now, cancellationToken))
            {
                ended.Add(record.Id);
            }
        }

        return new SessionAdmission(true, ended);
    }

    public Task<CreatedSession> CreateAsync(Guid organizationId, Guid userId, IReadOnlyList<string> amr, CancellationToken cancellationToken) =>
        CreateOnDeviceAsync(organizationId, userId, amr, null, cancellationToken);

    public async Task<CreatedSession> CreateOnDeviceAsync(Guid organizationId, Guid userId, IReadOnlyList<string> amr, Guid? deviceId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(amr);
        var token = NewToken();
        var now = time.GetUtcNow();
        var lifetime = await lifetimes.AbsoluteLifetimeAsync(organizationId, cancellationToken);
        var record = new SessionRecord(Guid.CreateVersion7(), userId, Hash(token), now, now, now, now + lifetime, [.. amr], null) { DeviceId = deviceId };
        await store.AddAsync(organizationId, record, cancellationToken);
        return new CreatedSession(token, ToInfo(record));
    }

    public Task MarkUnusualAsync(Guid organizationId, Guid sessionId, CancellationToken cancellationToken) => store.MarkUnusualAsync(organizationId, sessionId, cancellationToken);

    public async Task<SessionInfo?> ValidateAsync(Guid organizationId, string? token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 128)
        {
            return null;
        }

        var record = await store.FindByHashAsync(organizationId, Hash(token), cancellationToken);
        var now = time.GetUtcNow();
        if (record is null || !await IsLiveAsync(organizationId, record, now, cancellationToken))
        {
            return null;
        }

        if (now - record.LastSeenAt > TouchInterval)
        {
            await store.TouchAsync(organizationId, record.Id, now, cancellationToken);
        }

        return ToInfo(record);
    }

    public async Task<bool> IsWithinLifetimeAsync(Guid organizationId, Guid sessionId, CancellationToken cancellationToken) =>
        await store.FindByIdAsync(organizationId, sessionId, cancellationToken) is { } record
        && await WithinLifetimeAsync(organizationId, record, time.GetUtcNow(), cancellationToken);

    public async Task<SessionInfo?> FindLiveAsync(Guid organizationId, Guid sessionId, CancellationToken cancellationToken)
    {
        var record = await store.FindByIdAsync(organizationId, sessionId, cancellationToken);
        return record is not null && await IsLiveAsync(organizationId, record, time.GetUtcNow(), cancellationToken) ? ToInfo(record) : null;
    }

    private async Task<bool> IsLiveAsync(Guid organizationId, SessionRecord record, DateTimeOffset now, CancellationToken cancellationToken) =>
        record.RevokedAt is null && now - record.LastSeenAt < await IdleTimeoutAsync(organizationId, cancellationToken) && await WithinLifetimeAsync(organizationId, record, now, cancellationToken);

    public async Task<bool> RevokeAsync(Guid organizationId, string? token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 128)
        {
            return false;
        }

        var record = await store.FindByHashAsync(organizationId, Hash(token), cancellationToken);
        return record is not null && await store.RevokeAsync(organizationId, record.Id, SessionEnd.ByHolder, time.GetUtcNow(), cancellationToken);
    }

    public Task<bool> RevokeByIdAsync(Guid organizationId, Guid sessionId, CancellationToken cancellationToken) =>
        store.RevokeAsync(organizationId, sessionId, SessionEnd.BySystem, time.GetUtcNow(), cancellationToken);

    public Task<int> RevokeAllForUserAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) =>
        store.RevokeAllForUserAsync(organizationId, userId, time.GetUtcNow(), cancellationToken);

    public Task<int> RevokeOthersForUserAsync(Guid organizationId, Guid userId, Guid keepSessionId, CancellationToken cancellationToken) =>
        store.RevokeOthersForUserAsync(organizationId, userId, keepSessionId, time.GetUtcNow(), cancellationToken);

    public async Task<IReadOnlyList<OwnSession>> ListAsync(Guid organizationId, Guid userId, Guid currentSessionId, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var idle = await IdleTimeoutAsync(organizationId, cancellationToken);
        var live = new List<OwnSession>();
        foreach (var record in await store.ListOpenForUserAsync(organizationId, userId, now, cancellationToken))
        {
            if (await IsLiveAsync(organizationId, record, now, cancellationToken))
            {
                live.Add(new OwnSession(record.Id, record.CreatedAt, record.LastSeenAt, record.LastSeenAt + idle, record.AbsoluteExpiresAt, record.Id == currentSessionId, record.Unusual));
            }
        }

        return live;
    }

    public async Task<bool> EndAsync(Guid organizationId, Guid userId, Guid sessionId, CancellationToken cancellationToken) =>
        await store.FindByIdAsync(organizationId, sessionId, cancellationToken) is { } record
        && record.UserId == userId
        && await IsLiveAsync(organizationId, record, time.GetUtcNow(), cancellationToken)
        && await store.RevokeAsync(organizationId, sessionId, SessionEnd.ByHolder, time.GetUtcNow(), cancellationToken);

    public async Task<IReadOnlyList<Guid>> EndOthersAsync(Guid organizationId, Guid userId, Guid keepSessionId, CancellationToken cancellationToken)
    {
        var ended = new List<Guid>();
        foreach (var record in await store.ListOpenForUserAsync(organizationId, userId, time.GetUtcNow(), cancellationToken))
        {
            if (record.Id != keepSessionId && await store.RevokeAsync(organizationId, record.Id, SessionEnd.ByHolder, time.GetUtcNow(), cancellationToken))
            {
                ended.Add(record.Id);
            }
        }

        return ended;
    }

    public async Task<IReadOnlyList<UserSession>> ListLiveAsync(Guid organizationId, Guid userId, Guid? beforeId, int limit, CancellationToken cancellationToken)
    {
        // The same three rules as IsLiveAsync, applied by the store so that a page is full unless there is nothing more.
        var now = time.GetUtcNow();
        var lifetime = await lifetimes.AbsoluteLifetimeAsync(organizationId, cancellationToken);
        var idle = await IdleTimeoutAsync(organizationId, cancellationToken);
        var records = await store.ListLivePageAsync(organizationId, userId, now, now - idle, now - lifetime, beforeId, limit, cancellationToken);
        return [.. records.Select(r => new UserSession(r.Id, r.CreatedAt, r.LastSeenAt, r.LastSeenAt + idle, r.AbsoluteExpiresAt, r.Unusual))];
    }

    public async Task<bool> EndForUserAsync(Guid organizationId, Guid userId, Guid sessionId, CancellationToken cancellationToken)
    {
        if (await store.FindByIdAsync(organizationId, sessionId, cancellationToken) is not { } record || record.UserId != userId)
        {
            return false;
        }

        await store.RevokeAsync(organizationId, sessionId, SessionEnd.BySystem, time.GetUtcNow(), cancellationToken);
        return true;
    }

    public Task<int> SignOutAllAsync(Guid organizationId, CancellationToken cancellationToken) => store.SignOutAllAsync(organizationId, time.GetUtcNow(), cancellationToken);

    public Task<DateTimeOffset?> SignedOutBeforeAsync(Guid organizationId, CancellationToken cancellationToken) => store.SignedOutBeforeAsync(organizationId, cancellationToken);

    public async Task<string?> RotateAsync(Guid organizationId, Guid sessionId, CancellationToken cancellationToken)
    {
        var token = NewToken();
        return await store.ReplaceTokenHashAsync(organizationId, sessionId, Hash(token), cancellationToken) ? token : null;
    }

    private static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>
    /// AS-SES-18: the earlier of the end fixed at sign-in (so a lengthened setting extends nothing) and sign-in plus the organization's lifetime of now (so a shortened one applies at once).
    /// </summary>
    private async Task<bool> WithinLifetimeAsync(Guid organizationId, SessionRecord record, DateTimeOffset now, CancellationToken cancellationToken) =>
        !record.DeviceBlocked // FR-SES-007, FR-SES-008
        && (record.SignedOutBefore is not { } signedOut || record.CreatedAt > signedOut) // FR-SES-013
        && now < record.AbsoluteExpiresAt && now < record.CreatedAt + await lifetimes.AbsoluteLifetimeAsync(organizationId, cancellationToken);

    private static byte[] Hash(string token) => SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token));

    private static SessionInfo ToInfo(SessionRecord r) => new(r.Id, r.UserId, r.AuthTime, r.Amr);
}
