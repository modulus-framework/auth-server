using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Protocol.Contracts;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>
/// Revokes the token a client asked about at <c>/connect/revoke</c> and writes the audit record in the same transaction (FR-AUD-001, AS-AUD-02, Constitution V). It takes the place of
/// OpenIddict's <c>OpenIddictServerHandlers.Revocation.RevokeToken</c>, which saves the revocation by itself, and keeps its three refusals. The client has been authenticated and shown
/// to own the token by then. A request that revokes nothing (unknown, expired or already revoked token) never gets here. The record never holds the token.
/// </summary>
public sealed class RevokeTokenWithAudit(
    IOrganizationContextAccessor context, IProtocolClientDirectory clients, IOpenIddictTokenManager tokens, Stores.ProtocolDbContext db, TimeProvider time, IServiceProvider services)
    : IOpenIddictServerHandler<HandleRevocationRequestContext>
{
    public async ValueTask HandleAsync(HandleRevocationRequestContext handlerContext)
    {
        ArgumentNullException.ThrowIfNull(handlerContext);
        var cancellationToken = handlerContext.CancellationToken;
        var principal = handlerContext.GenericTokenPrincipal;
        if (principal?.GetTokenId() is not { Length: > 0 } identifier)
        {
            handlerContext.Reject(Errors.UnsupportedTokenType, "This token cannot be revoked.");
            return;
        }

        if (await tokens.FindByIdAsync(identifier, cancellationToken) is not { } token)
        {
            handlerContext.Reject(Errors.InvalidToken, "The token is invalid.");
            return;
        }

        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        var clientId = handlerContext.Request.ClientId!;
        // Authenticated a moment ago; if it has been disabled since, nothing is changed.
        var application = (await clients.FindAsync(organization, clientId, cancellationToken))?.ApplicationId
            ?? throw new InvalidOperationException("The client directory gave no application id, so the revocation cannot be audited.");

        // The token manager saves through this context, so its change is part of this transaction. Leaving without a commit rolls it back.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await tokens.TryRevokeAsync(token, cancellationToken))
        {
            handlerContext.Reject(Errors.UnsupportedTokenType, "This token cannot be revoked.");
            return;
        }

        var (targetType, targetId) = Subject(principal, clientId, application);
        await OutboxAudit.AppendAsync(
            (NpgsqlConnection)db.Database.GetDbConnection(),
            (NpgsqlTransaction)transaction.GetDbTransaction(),
            organization,
            new AuditEntry(Action(principal), "client", application, targetType, targetId),
            services.GetService(typeof(ICorrelationContext)) is ICorrelationContext correlation ? correlation.Id : null,
            time.GetUtcNow(),
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static string Action(ClaimsPrincipal principal) => principal.GetTokenType() switch
    {
        TokenTypeIdentifiers.RefreshToken => "token.refresh.revoke",
        TokenTypeIdentifiers.AccessToken => "token.access.revoke",
        _ => "token.revoke",
    };

    /// <summary>Whose access the token was: the person's, or for a client-credentials token the client itself.</summary>
    private static (string? Type, Guid? Id) Subject(ClaimsPrincipal principal, string clientId, Guid application)
    {
        var subject = principal.GetClaim(Claims.Subject);
        return string.Equals(subject, clientId, StringComparison.Ordinal) ? ("application", application)
            : Guid.TryParse(subject, out var user) ? ("user", user)
            : (null, null);
    }
}
