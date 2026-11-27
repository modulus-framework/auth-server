using System.Diagnostics.Metrics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using OpenIddict.Server;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Web.RateLimiting;
using Synvro.Modules.Protocol.Contracts;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>The one attempt of a request that may authenticate a client. A request that ends without an answer, through a failure of ours, gives its place back and counts nothing.</summary>
public sealed class ClientAuthenticationAttempt
{
    internal RateAttempt? Attempt { get; set; }

    /// <summary>Called by the protocol pipeline as every request leaves it; does nothing once the outcome is settled.</summary>
    internal async Task ReleaseAsync()
    {
        if (Attempt is { } attempt)
        {
            Attempt = null;
            await attempt.EndAsync(failed: false);
        }
    }
}

/// <summary>
/// Limits failed client authentication at the token, introspection and revocation endpoints (security baseline, "Abuse limits"; AB-10; owner decisions 2026-11-27, spec 007 section 9),
/// together for the three: per organization, <see cref="PerClient"/> for one client id from one address and <see cref="PerAddress"/> for one address whatever it names. There is
/// deliberately no limit on a client id alone, which anyone who knows the id could use up. Only failures count, but a used-up limit refuses every request, the right secret included, or it
/// would not stop guessing. It asks before anything looks at the client, OpenIddict's own checks included, so that unknown client ids count too.
/// </summary>
public sealed class LimitClientAuthentication(IOrganizationContextAccessor context, SharedRateLimiter limiter, ClientAuthenticationAttempt current) :
    IOpenIddictServerHandler<ValidateTokenRequestContext>,
    IOpenIddictServerHandler<ValidateIntrospectionRequestContext>,
    IOpenIddictServerHandler<ValidateRevocationRequestContext>
{
    /// <summary>Before every other step that validates a request, ours and OpenIddict's.</summary>
    public const int Order = -2_147_450_000;

    internal static readonly RateRule[] PerClient = [new(10, TimeSpan.FromMinutes(1)), new(30, TimeSpan.FromMinutes(10))];
    internal static readonly RateRule[] PerAddress = [new(30, TimeSpan.FromMinutes(1)), new(90, TimeSpan.FromMinutes(10))];

    // How many requests may be between the question and their outcome: requests that arrive together can pass a failure limit by at most this many, less one.
    private const int PendingPerClient = 50;
    private const int PendingPerAddress = 150;

    private static readonly Meter Meter = new("Synvro.Protocol");
    private static readonly Counter<long> Refused = Meter.CreateCounter<long>("synvro.client_authentication.refused.total", description: "Requests refused because of too many failed client authentications");

    internal static void PublishZero() => Refused.Add(0);

    public ValueTask HandleAsync(ValidateTokenRequestContext handlerContext) => BeginAsync(handlerContext, handlerContext!.ClientId);

    public ValueTask HandleAsync(ValidateIntrospectionRequestContext handlerContext) => BeginAsync(handlerContext, handlerContext!.ClientId);

    public ValueTask HandleAsync(ValidateRevocationRequestContext handlerContext) => BeginAsync(handlerContext, handlerContext!.ClientId);

    private async ValueTask BeginAsync(BaseValidatingContext handlerContext, string? clientId)
    {
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        var http = handlerContext.Transaction.GetHttpRequest()?.HttpContext ?? throw new InvalidOperationException("No HTTP request to limit.");
        var address = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var key = $"r:{organization}:rl:client-auth:{address}";
        var budgets = new List<FailureBudget> { new(key, PerAddress, PendingPerAddress) };
        if (!string.IsNullOrEmpty(clientId))
        {
            // Hashed: the value is whatever the caller sent, of any length, and may be a secret put in the wrong field.
            budgets.Add(new FailureBudget($"{key}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(clientId)))}", PerClient, PendingPerClient));
        }

        var attempt = await limiter.BeginAttemptAsync(budgets, handlerContext.CancellationToken);
        if (attempt.Allowed)
        {
            current.Attempt = attempt;
            return;
        }

        Refused.Add(1);
        var seconds = Math.Max(1, (int)Math.Ceiling(attempt.RetryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        // OpenIddict picks the status from the OAuth error; this answer is a 429 (security baseline), so it is set as the response starts.
        http.Response.OnStarting(() =>
        {
            http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            http.Response.Headers.RetryAfter = seconds;
            return Task.CompletedTask;
        });
        handlerContext.Reject(Errors.TemporarilyUnavailable, "Too many failed client authentications. Try again later.");
    }
}

/// <summary>
/// Gives the attempt of <see cref="LimitClientAuthentication"/> its outcome as the answer is about to be written: a failure is an <c>invalid_client</c> answer, whichever step gave it.
/// Every such failure is counted and then audited (FR-AUD-001), with the application when the client id names an active one and never with anything the caller sent. If the record cannot
/// be saved the request fails instead of answering. Requests the limit turns away are not recorded, so a flood cannot grow the audit chain without end.
/// </summary>
public sealed class SettleClientAuthentication(
    IOrganizationContextAccessor context, IProtocolClientDirectory clients, ClientAuthenticationAttempt current, Stores.ProtocolDbContext db, TimeProvider time, IServiceProvider services) :
    IOpenIddictServerHandler<ApplyTokenResponseContext>,
    IOpenIddictServerHandler<ApplyIntrospectionResponseContext>,
    IOpenIddictServerHandler<ApplyRevocationResponseContext>
{
    public ValueTask HandleAsync(ApplyTokenResponseContext handlerContext) => SettleAsync(handlerContext?.Request?.ClientId, handlerContext!.Response.Error);

    public ValueTask HandleAsync(ApplyIntrospectionResponseContext handlerContext) => SettleAsync(handlerContext?.Request?.ClientId, handlerContext!.Response.Error);

    public ValueTask HandleAsync(ApplyRevocationResponseContext handlerContext) => SettleAsync(handlerContext?.Request?.ClientId, handlerContext!.Response.Error);

    private async ValueTask SettleAsync(string? clientId, string? error)
    {
        if (current.Attempt is not { } attempt)
        {
            return;
        }

        current.Attempt = null;
        var failed = string.Equals(error, Errors.InvalidClient, StringComparison.Ordinal);
        await attempt.EndAsync(failed);
        if (failed)
        {
            // A caller that goes away must not escape the record, so nothing here is cancelled with the request.
            await AuditAsync(clientId, CancellationToken.None);
        }
    }

    private async Task AuditAsync(string? clientId, CancellationToken cancellationToken)
    {
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        var application = string.IsNullOrEmpty(clientId) ? null : (await clients.FindAsync(organization, clientId, cancellationToken))?.ApplicationId;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await OutboxAudit.AppendAsync(
            (NpgsqlConnection)db.Database.GetDbConnection(),
            (NpgsqlTransaction)transaction.GetDbTransaction(),
            organization,
            new AuditEntry("client.authentication", "anonymous", null, application is null ? null : "application", application) { Outcome = AuditEntry.Failed, Failure = Errors.InvalidClient },
            services.GetService(typeof(ICorrelationContext)) is ICorrelationContext correlation ? correlation.Id : null,
            time.GetUtcNow(),
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
