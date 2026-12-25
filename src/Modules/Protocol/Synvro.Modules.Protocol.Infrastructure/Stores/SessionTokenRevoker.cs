using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OpenIddict.Abstractions;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Modules.Protocol.Infrastructure.Stores;

/// <summary>Revokes every valid authorization created under a session and its tokens. The organization comes from the request context and must match the argument (fails closed).</summary>
public sealed partial class SessionTokenRevoker(ProtocolDbContext db, IOpenIddictAuthorizationManager authorizations, IOpenIddictTokenManager tokens, IOrganizationContextAccessor context, IProtocolClientDirectory directory, LogoutTokenFactory logoutTokens, TimeProvider time, ILogger<SessionTokenRevoker> logger) : ISessionTokenRevoker, IClientTokenRevoker, IUserTokenRevoker, IUserApplicationTokenRevoker, IOrganizationTokenRevoker
{
    public async Task<int> RevokeForSessionAsync(Guid organizationId, Guid sessionId, CancellationToken cancellationToken)
    {
        if (context.Current is not { } current || current.OrganizationId.Value != organizationId)
        {
            throw new OrganizationContextMissingException();
        }

        var families = await db.Set<OidcAuthorization>().Where(a => a.SessionId == sessionId && a.Status == OpenIddictConstants.Statuses.Valid)
            .Select(a => new { a.Id, ClientId = a.Application!.ClientId, a.Subject }).ToListAsync(cancellationToken);
        foreach (var family in families)
        {
            var text = family.Id.ToString();
            if (await authorizations.FindByIdAsync(text, cancellationToken) is { } authorization)
            {
                await authorizations.TryRevokeAsync(authorization, cancellationToken);
            }

            await tokens.RevokeByAuthorizationIdAsync(text, cancellationToken);
        }

        await QueueBackchannelLogoutsAsync(current, sessionId, families.Where(f => f.ClientId is not null && f.Subject is not null).Select(f => (f.ClientId!, f.Subject!)).Distinct().ToList(), cancellationToken);
        return families.Count;
    }

    /// <summary>
    /// FR-AUT-004, AS-AUT-05: one logout token per application that had a family under the session and registered an endpoint. Signed now (the keys live in this process), delivered by the worker with retry.
    /// A failure here must not undo the logout, so it is logged (no token, no secret) and the session stays ended.
    /// </summary>
    private async Task QueueBackchannelLogoutsAsync(IOrganizationContext current, Guid sessionId, IReadOnlyList<(string ClientId, string Subject)> clients, CancellationToken cancellationToken)
    {
        foreach (var (clientId, subject) in clients)
        {
            try
            {
                var application = await directory.FindAsync(current.OrganizationId.Value, clientId, cancellationToken);
                if (application?.BackchannelLogoutUri is not { } endpoint)
                {
                    continue;
                }

                var now = time.GetUtcNow();
                var token = logoutTokens.Create(current.OrganizationId.Value, current.Issuer, clientId, subject, sessionId.ToString(), application.IdTokenSigningAlg);
                if (!await db.Set<BackchannelLogoutRow>().AnyAsync(r => r.SessionId == sessionId && r.ClientId == clientId, cancellationToken))
                {
                    db.Set<BackchannelLogoutRow>().Add(new BackchannelLogoutRow
                    {
                        Id = Guid.CreateVersion7(),
                        SessionId = sessionId,
                        ClientId = clientId,
                        Endpoint = endpoint,
                        LogoutToken = token,
                        NextAttemptAt = now,
                        ExpiresAt = now + LogoutTokenFactory.Lifetime,
                        CreatedAt = now,
                    });
                    await db.SaveChangesAsync(cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogQueueFailed(logger, current.OrganizationId.Value, ex.GetType().Name);
            }
        }
    }

    /// <summary>
    /// AS-USR-54: turns the organization's pending logouts into signed tokens in the delivery queue. A row leaves the table in the same save as its token enters the queue; a failure to sign
    /// throws and keeps it.
    /// </summary>
    internal async Task<int> SignPendingLogoutsAsync(CancellationToken cancellationToken)
    {
        var current = context.Current ?? throw new OrganizationContextMissingException();
        var pending = await db.Set<PendingLogoutRow>().OrderBy(r => r.CreatedAt).Take(500).ToListAsync(cancellationToken);
        foreach (var row in pending)
        {
            var application = await directory.FindAsync(current.OrganizationId.Value, row.ClientId, cancellationToken);
            if (application?.BackchannelLogoutUri is { } endpoint
                && !await db.Set<BackchannelLogoutRow>().AnyAsync(r => r.SessionId == row.SessionId && r.ClientId == row.ClientId, cancellationToken))
            {
                var now = time.GetUtcNow();
                db.Set<BackchannelLogoutRow>().Add(new BackchannelLogoutRow
                {
                    Id = Guid.CreateVersion7(),
                    SessionId = row.SessionId,
                    ClientId = row.ClientId,
                    Endpoint = endpoint,
                    LogoutToken = logoutTokens.Create(current.OrganizationId.Value, current.Issuer, row.ClientId, row.Subject, row.SessionId.ToString(), application.IdTokenSigningAlg),
                    NextAttemptAt = now,
                    ExpiresAt = now + LogoutTokenFactory.Lifetime,
                    CreatedAt = now,
                });
            }

            db.Set<PendingLogoutRow>().Remove(row);
            await db.SaveChangesAsync(cancellationToken);
        }

        return pending.Count;
    }

    [LoggerMessage(EventId = 30, Level = LogLevel.Warning, Message = "Could not queue a back-channel logout for organization {OrganizationId}: {ErrorType}")]
    private static partial void LogQueueFailed(ILogger logger, Guid organizationId, string errorType);

    public async Task<int> RevokeForUserAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        if (context.Current is not { } current || current.OrganizationId.Value != organizationId)
        {
            throw new OrganizationContextMissingException();
        }

        var subject = userId.ToString();
        var families = await db.Set<OidcAuthorization>().Where(a => a.Subject == subject && a.Status == OpenIddictConstants.Statuses.Valid)
            .Select(a => new { a.Id, a.SessionId, ClientId = a.Application!.ClientId }).ToListAsync(cancellationToken);
        foreach (var family in families)
        {
            if (await authorizations.FindByIdAsync(family.Id.ToString(), cancellationToken) is { } authorization)
            {
                await authorizations.TryRevokeAsync(authorization, cancellationToken);
            }
        }

        await tokens.RevokeBySubjectAsync(subject, cancellationToken);

        // Suspension ends the user's sessions: the applications of each session are told too (FR-AUT-004).
        foreach (var session in families.Where(f => f.SessionId is not null && f.ClientId is not null).GroupBy(f => f.SessionId!.Value))
        {
            await QueueBackchannelLogoutsAsync(current, session.Key, session.Select(f => (f.ClientId!, subject)).Distinct().ToList(), cancellationToken);
        }

        return families.Count;
    }

    /// <summary>
    /// FR-SES-013, AS-SES-28: the request's part of signing everyone out. One logout for each (session, application) that holds a valid family of a person and registered an endpoint, signed here because the
    /// keys and the issuer live in this process; nothing is revoked (the Worker's sweep does that, <see cref="IOrganizationTokenSweep"/>). Returns the families still to be swept.
    /// </summary>
    public async Task<int> QueueSignOutAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        if (context.Current is not { } current || current.OrganizationId.Value != organizationId)
        {
            throw new OrganizationContextMissingException();
        }

        // Families made under a person's sign-in session: the ones of machine clients have none.
        var valid = db.Set<OidcAuthorization>().Where(a => a.SessionId != null && a.Status == OpenIddictConstants.Statuses.Valid);
        var pending = await valid.CountAsync(cancellationToken);
        var clients = await valid.Where(a => a.Subject != null && a.Application != null)
            .Select(a => new { a.SessionId, ClientId = a.Application!.ClientId, a.Subject }).Distinct().ToListAsync(cancellationToken);
        foreach (var session in clients.Where(f => f.ClientId is not null).GroupBy(f => f.SessionId!.Value))
        {
            await QueueBackchannelLogoutsAsync(current, session.Key, session.Select(f => (f.ClientId!, f.Subject!)).ToList(), cancellationToken);
        }

        return pending;
    }

    public async Task<int> RevokeForUserAndApplicationAsync(Guid organizationId, Guid userId, Guid applicationId, CancellationToken cancellationToken)
    {
        if (context.Current is not { } current || current.OrganizationId.Value != organizationId)
        {
            throw new OrganizationContextMissingException();
        }

        // The id is module 008's; the families point at the protocol layer's mirror row, which only the client id links to it.
        if (await directory.ClientIdOfAsync(organizationId, applicationId, cancellationToken) is not { } clientId)
        {
            return 0;
        }

        var subject = userId.ToString();
        var families = await db.Set<OidcAuthorization>().Where(a => a.Subject == subject && a.Application!.ClientId == clientId && a.Status == OpenIddictConstants.Statuses.Valid)
            .Select(a => a.Id).ToListAsync(cancellationToken);
        foreach (var family in families)
        {
            var text = family.ToString();
            if (await authorizations.FindByIdAsync(text, cancellationToken) is { } authorization)
            {
                await authorizations.TryRevokeAsync(authorization, cancellationToken);
            }

            await tokens.RevokeByAuthorizationIdAsync(text, cancellationToken);
        }

        return families.Count;
    }

    public async Task<int> RevokeForUserExceptSessionAsync(Guid organizationId, Guid userId, Guid keepSessionId, CancellationToken cancellationToken)
    {
        if (context.Current is not { } current || current.OrganizationId.Value != organizationId)
        {
            throw new OrganizationContextMissingException();
        }

        var subject = userId.ToString();
        var families = await db.Set<OidcAuthorization>().Where(a => a.Subject == subject && a.Status == OpenIddictConstants.Statuses.Valid)
            .Select(a => new { a.Id, a.SessionId, ClientId = a.Application!.ClientId }).ToListAsync(cancellationToken);
        var ended = families.Where(f => f.SessionId != keepSessionId).ToList();
        foreach (var family in families)
        {
            var text = family.Id.ToString();
            if (family.SessionId == keepSessionId)
            {
                // The family stays, so that its access tokens still pass the authorization check; what could make new tokens (refresh tokens, codes) ends.
                await foreach (var token in tokens.FindByAuthorizationIdAsync(text, cancellationToken))
                {
                    // The ID token stays too: signing out needs it as the hint, and it can make nothing new.
                    if (await tokens.GetTypeAsync(token, cancellationToken) is not (OpenIddictConstants.TokenTypeIdentifiers.AccessToken or OpenIddictConstants.TokenTypeIdentifiers.IdentityToken))
                    {
                        await tokens.TryRevokeAsync(token, cancellationToken);
                    }
                }

                continue;
            }

            if (await authorizations.FindByIdAsync(text, cancellationToken) is { } authorization)
            {
                await authorizations.TryRevokeAsync(authorization, cancellationToken);
            }

            await tokens.RevokeByAuthorizationIdAsync(text, cancellationToken);
        }

        // The applications of each ended session are told, as when a session is ended any other way (FR-AUT-004).
        foreach (var session in ended.Where(f => f.SessionId is not null && f.ClientId is not null).GroupBy(f => f.SessionId!.Value))
        {
            await QueueBackchannelLogoutsAsync(current, session.Key, session.Select(f => (f.ClientId!, subject)).Distinct().ToList(), cancellationToken);
        }

        return ended.Count;
    }

    public async Task<int> RevokeForClientAsync(Guid organizationId, string clientId, CancellationToken cancellationToken)
    {
        if (context.Current is not { } current || current.OrganizationId.Value != organizationId)
        {
            throw new OrganizationContextMissingException();
        }

        var application = await db.Set<OidcApplication>().Where(a => a.ClientId == clientId).Select(a => a.Id).Cast<Guid?>().FirstOrDefaultAsync(cancellationToken);
        if (application is not { } applicationId)
        {
            return 0;
        }

        var count = 0;
        var families = await db.Set<OidcAuthorization>().Where(a => a.Application!.Id == applicationId && a.Status == OpenIddictConstants.Statuses.Valid).Select(a => a.Id).ToListAsync(cancellationToken);
        foreach (var id in families)
        {
            var text = id.ToString();
            if (await authorizations.FindByIdAsync(text, cancellationToken) is { } authorization)
            {
                await authorizations.TryRevokeAsync(authorization, cancellationToken);
            }

            await tokens.RevokeByAuthorizationIdAsync(text, cancellationToken);
            count++;
        }

        // Tokens without a family (client credentials) still count: a disabled application's access tokens stop being active.
        var loose = await db.Set<OidcToken>().Where(t => t.Application!.Id == applicationId && t.Status == OpenIddictConstants.Statuses.Valid).Select(t => t.Id).ToListAsync(cancellationToken);
        foreach (var id in loose)
        {
            if (await tokens.FindByIdAsync(id.ToString(), cancellationToken) is { } token && await tokens.TryRevokeAsync(token, cancellationToken))
            {
                count++;
            }
        }

        return count;
    }
}
