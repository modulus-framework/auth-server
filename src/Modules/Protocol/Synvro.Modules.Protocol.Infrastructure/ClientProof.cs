using System.Text;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;
using Npgsql;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using Synvro.Modules.Protocol.Contracts;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>
/// Client authentication, by secret or by signed assertion (<c>private_key_jwt</c>, FR-APP-002). For an assertion OpenIddict has checked the signature against the client's registered keys, the
/// <c>typ</c>, issuer, subject, audience and expiry; this adds what it does not: the algorithm allow-list, a short lifetime and a <c>jti</c> that is accepted once.
/// </summary>
public sealed class ClientProof(IProtocolClientDirectory clients, Stores.ProtocolDbContext db, TimeProvider time)
{
    public static readonly string[] Algorithms = ["ES256", "RS256", "PS256"];

    /// <summary>The longest an assertion may still be valid when it is presented.</summary>
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan Skew = TimeSpan.FromMinutes(1);

    public static bool IsAssertion(OpenIddictRequest? request) => !string.IsNullOrEmpty(request?.ClientAssertion) || !string.IsNullOrEmpty(request?.ClientAssertionType);

    /// <summary>The authenticated client, or null. With an assertion the secret is never looked at, and the other way round.</summary>
    public async Task<ProtocolClient?> AuthenticateAsync(OpenIddictServerTransaction transaction, Guid organizationId, string clientId, string? secret, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        if (!IsAssertion(transaction.Request))
        {
            return await clients.AuthenticateAsync(organizationId, clientId, secret, cancellationToken);
        }

        // Only what OpenIddict's own authentication step of this request has verified counts.
        var verified = transaction.GetProperty<ProcessAuthenticationContext>(typeof(ProcessAuthenticationContext).FullName!)?.ClientAssertionPrincipal;
        if (verified is null
            || !string.IsNullOrEmpty(secret)
            || transaction.Request!.ClientAssertionType != ClientAssertionTypes.JwtBearer
            || verified.GetClaim(Claims.Subject) != clientId)
        {
            return null;
        }

        var assertion = new JsonWebToken(transaction.Request.ClientAssertion);
        var now = time.GetUtcNow();
        if (!Algorithms.Contains(assertion.Alg, StringComparer.Ordinal)
            || string.IsNullOrEmpty(assertion.Id) || assertion.Id.Length > 128
            || verified.GetExpirationDate() is not { } expires || expires > now + MaxLifetime + Skew
            || await clients.AuthenticateByKeyAsync(organizationId, clientId, cancellationToken) is not { } client)
        {
            return null;
        }

        return await ConsumeAsync(organizationId, clientId, assertion.Id, expires + MaxLifetime, cancellationToken) ? client : null;
    }

    private async Task<bool> ConsumeAsync(Guid organizationId, string clientId, string jti, DateTimeOffset keepUntil, CancellationToken cancellationToken)
    {
        // Hashed: both are the caller's text. Per client, so one client cannot use up another's identifiers.
        var id = "assertion:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(clientId.Length + ":" + clientId + jti)));
        var now = time.GetUtcNow();
        await db.Set<Stores.ConsumedTokenRow>().Where(r => r.ExpiresAt < now).ExecuteDeleteAsync(cancellationToken);
        var row = new Stores.ConsumedTokenRow { OrganizationId = organizationId, TokenId = id, ConsumedAt = now, ExpiresAt = keepUntil.ToUniversalTime() };
        db.Add(row);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.Entry(row).State = EntityState.Detached; // seen before
            return false;
        }
    }
}

/// <summary>
/// Runs first: a request with an assertion may leave <c>client_id</c> out (RFC 7521 section 4.2), so it is taken from the assertion's subject for the steps that need it before authentication
/// (limits, the application mirror). It is not trusted by that: OpenIddict then requires the signature of that client and that issuer and subject equal it.
/// </summary>
public sealed class ReadClientIdFromAssertion :
    IOpenIddictServerHandler<ValidateTokenRequestContext>,
    IOpenIddictServerHandler<ValidateIntrospectionRequestContext>,
    IOpenIddictServerHandler<ValidateRevocationRequestContext>
{
    public const int Order = LimitClientAuthentication.Order - 1_000;

    public ValueTask HandleAsync(ValidateTokenRequestContext handlerContext) => Read(handlerContext?.Request);

    public ValueTask HandleAsync(ValidateIntrospectionRequestContext handlerContext) => Read(handlerContext?.Request);

    public ValueTask HandleAsync(ValidateRevocationRequestContext handlerContext) => Read(handlerContext?.Request);

    private static ValueTask Read(OpenIddictRequest? request)
    {
        if (request is { ClientId: null or "", ClientAssertion: { Length: > 0 and <= 8192 } assertion } && new JsonWebTokenHandler().CanReadToken(assertion))
        {
            try
            {
                if (new JsonWebToken(assertion).Subject is { Length: > 0 and <= 200 } subject)
                {
                    request.ClientId = subject;
                }
            }
            catch (ArgumentException)
            {
                // Not a token: the authentication step refuses it.
            }
        }

        return default;
    }
}
