using System.Security.Cryptography;
using Synvro.Modules.Sessions.Contracts;

namespace Synvro.Modules.Sessions.Application;

/// <summary>Defaults are 1 hour idle and 12 hours absolute *(proposed)*; per-organization policies come with FR-SES-002.</summary>
public sealed record SessionPolicy(TimeSpan IdleTimeout, TimeSpan AbsoluteLifetime)
{
    public SessionPolicy()
        : this(TimeSpan.FromHours(1), TimeSpan.FromHours(12))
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
    DateTimeOffset? RevokedAt);

/// <summary>Persistence port. Every call is scoped to one organization (row-level security in the implementation).</summary>
public interface ISessionStore
{
    Task AddAsync(Guid organizationId, SessionRecord record, CancellationToken cancellationToken);

    Task<SessionRecord?> FindByHashAsync(Guid organizationId, byte[] tokenHash, CancellationToken cancellationToken);

    Task TouchAsync(Guid organizationId, Guid sessionId, DateTimeOffset now, CancellationToken cancellationToken);

    Task<bool> RevokeAsync(Guid organizationId, Guid sessionId, DateTimeOffset now, CancellationToken cancellationToken);

    Task<int> RevokeAllForUserAsync(Guid organizationId, Guid userId, DateTimeOffset now, CancellationToken cancellationToken);
}

public sealed class SessionService(ISessionStore store, TimeProvider time, SessionPolicy policy) : ISessionService
{
    private static readonly TimeSpan TouchInterval = TimeSpan.FromMinutes(1);

    public async Task<CreatedSession> CreateAsync(Guid organizationId, Guid userId, IReadOnlyList<string> amr, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(amr);
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var now = time.GetUtcNow();
        var record = new SessionRecord(Guid.CreateVersion7(), userId, Hash(token), now, now, now, now + policy.AbsoluteLifetime, [.. amr], null);
        await store.AddAsync(organizationId, record, cancellationToken);
        return new CreatedSession(token, ToInfo(record));
    }

    public async Task<SessionInfo?> ValidateAsync(Guid organizationId, string? token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 128)
        {
            return null;
        }

        var record = await store.FindByHashAsync(organizationId, Hash(token), cancellationToken);
        var now = time.GetUtcNow();
        if (record is null || record.RevokedAt is not null || now >= record.AbsoluteExpiresAt || now - record.LastSeenAt >= policy.IdleTimeout)
        {
            return null;
        }

        if (now - record.LastSeenAt > TouchInterval)
        {
            await store.TouchAsync(organizationId, record.Id, now, cancellationToken);
        }

        return ToInfo(record);
    }

    public async Task<bool> RevokeAsync(Guid organizationId, string? token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 128)
        {
            return false;
        }

        var record = await store.FindByHashAsync(organizationId, Hash(token), cancellationToken);
        return record is not null && await store.RevokeAsync(organizationId, record.Id, time.GetUtcNow(), cancellationToken);
    }

    public Task<bool> RevokeByIdAsync(Guid organizationId, Guid sessionId, CancellationToken cancellationToken) =>
        store.RevokeAsync(organizationId, sessionId, time.GetUtcNow(), cancellationToken);

    public Task<int> RevokeAllForUserAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) =>
        store.RevokeAllForUserAsync(organizationId, userId, time.GetUtcNow(), cancellationToken);

    private static byte[] Hash(string token) => SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token));

    private static SessionInfo ToInfo(SessionRecord r) => new(r.Id, r.UserId, r.AuthTime, r.Amr);
}
