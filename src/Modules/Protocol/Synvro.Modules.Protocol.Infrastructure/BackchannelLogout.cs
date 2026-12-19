using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Configuration;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.Protocol.Infrastructure;

/// <summary>Settings of the back-channel logout worker (FR-AUT-004).</summary>
public sealed class BackchannelLogoutOptions
{
    public const string Section = "Protocol:BackchannelLogout";

    public bool Enabled { get; set; } = true;

    /// <summary>Development and tests only: lets the worker call loopback and private addresses. Off by default (AB-16, SSRF).</summary>
    public bool AllowPrivateNetworks { get; set; }

    [System.ComponentModel.DataAnnotations.Range(1, 60)]
    public int PollSeconds { get; set; } = 5;

    [System.ComponentModel.DataAnnotations.Range(1, 30)]
    public int RequestTimeoutSeconds { get; set; } = 5;

    [System.ComponentModel.DataAnnotations.Range(1, 100)]
    public int BatchSize { get; set; } = 20;

    /// <summary>How long a delivered or dead row (without its token) is kept.</summary>
    [System.ComponentModel.DataAnnotations.Range(1, 365)]
    public int RetentionDays { get; set; } = 7;
}

internal static class BackchannelMetrics
{
    public static readonly Meter Meter = new("Synvro.Protocol.BackchannelLogout");
    public static readonly Counter<long> Attempts = Meter.CreateCounter<long>("synvro.protocol.backchannel_logout.attempts.total", description: "Delivery attempts by outcome (delivered, retry, dead)");
}

/// <summary>
/// Builds the logout token of OIDC Back-Channel Logout 1.0: signed by the organization's key, <c>typ</c> <c>logout+jwt</c>, audience the client, the <c>events</c> member, a <c>sid</c> and never a <c>nonce</c>.
/// It lives five minutes, which bounds the retries (<see cref="BackchannelLogoutDelivery.Backoff"/>).
/// </summary>
public sealed class LogoutTokenFactory(IOrganizationKeyProvider keys, TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    public const string EventName = "http://schemas.openid.net/event/backchannel-logout";

    public string Create(Guid organizationId, Uri issuer, string clientId, string subject, string sessionId)
    {
        var credentials = keys.SigningCredentials(organizationId) is { Count: > 0 } list ? list[0] : throw new InvalidOperationException("The organization has no signing key.");
        var now = time.GetUtcNow();
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = issuer.AbsoluteUri,
            Audience = clientId,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = (now + Lifetime).UtcDateTime,
            TokenType = "logout+jwt",
            SigningCredentials = credentials,
            Claims = new Dictionary<string, object>
            {
                ["jti"] = Guid.CreateVersion7().ToString("N"),
                ["sub"] = subject,
                ["sid"] = sessionId,
                ["events"] = new Dictionary<string, object> { [EventName] = new Dictionary<string, object>() },
            },
        };
        return new JsonWebTokenHandler().CreateToken(descriptor);
    }
}

public readonly record struct DeliveryRunResult(int Delivered, int Retried, int Dead);

/// <summary>
/// Delivers queued logout tokens (AS-AUT-05): a POST of <c>logout_token</c> as a form to the registered endpoint; 200 or 204 is success, anything else is retried with backoff until
/// the token would expire, then the row is dead-lettered. Rows are claimed with <c>FOR UPDATE SKIP LOCKED</c> in a per-organization transaction (row-level security applies).
/// </summary>
public sealed partial class BackchannelLogoutDelivery(NpgsqlDataSource dataSource, IOrganizationLister organizations, IHttpClientFactory httpClients, TimeProvider time, ILogger<BackchannelLogoutDelivery> logger)
{
    public const string HttpClientName = "backchannel-logout";

    /// <summary>Delay before attempt 2, 3, ...; with five minutes of token life the sixth attempt is the last that can still succeed.</summary>
    private static readonly TimeSpan[] Backoff = [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(240)];

    public async Task<DeliveryRunResult> RunOnceAsync(BackchannelLogoutOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        int delivered = 0, retried = 0, dead = 0;
        foreach (var organization in await organizations.ListIdsAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var result = await RunOrganizationAsync(organization, options, cancellationToken);
                delivered += result.Delivered;
                retried += result.Retried;
                dead += result.Dead;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogOrganizationFailed(logger, organization, ex.GetType().Name);
            }
        }

        return new DeliveryRunResult(delivered, retried, dead);
    }

    private async Task<DeliveryRunResult> RunOrganizationAsync(Guid organization, BackchannelLogoutOptions options, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var due = new List<(Guid Id, string ClientId, string Endpoint, string Token, int Attempts, DateTimeOffset ExpiresAt)>();
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var scope = new NpgsqlCommand("SELECT set_config('app.organization_id', @org, true)", connection, transaction))
        {
            scope.Parameters.AddWithValue("org", organization.ToString());
            await scope.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var claim = new NpgsqlCommand(
            "SELECT id, client_id, endpoint, logout_token, attempts, expires_at FROM protocol.backchannel_logout_deliveries WHERE organization_id = @org AND status = 'Pending' AND next_attempt_at <= @now ORDER BY next_attempt_at LIMIT @batch FOR UPDATE SKIP LOCKED",
            connection,
            transaction))
        {
            claim.Parameters.AddWithValue("org", organization);
            claim.Parameters.AddWithValue("now", now);
            claim.Parameters.AddWithValue("batch", options.BatchSize);
            await using var reader = await claim.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                due.Add((reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? string.Empty : reader.GetString(3), reader.GetInt32(4), reader.GetFieldValue<DateTimeOffset>(5)));
            }
        }

        int delivered = 0, retried = 0, dead = 0;
        foreach (var item in due)
        {
            var attempts = item.Attempts + 1;
            var error = await PostAsync(item.Endpoint, item.Token, options, cancellationToken);
            var finished = time.GetUtcNow();
            string status;
            if (error is null)
            {
                status = "Delivered";
                delivered++;
            }
            else if (attempts > Backoff.Length || finished + Backoff[attempts - 1] >= item.ExpiresAt)
            {
                status = "Dead";
                dead++;
            }
            else
            {
                status = "Pending";
                retried++;
            }

            var finishedRow = status != "Pending";
            await using var update = new NpgsqlCommand(
                "UPDATE protocol.backchannel_logout_deliveries SET status = @status, attempts = @attempts, last_error = @error, next_attempt_at = @next, completed_at = @completed, logout_token = CASE WHEN @done THEN NULL ELSE logout_token END WHERE id = @id",
                connection,
                transaction);
            update.Parameters.AddWithValue("status", status);
            update.Parameters.AddWithValue("attempts", attempts);
            update.Parameters.Add(new NpgsqlParameter("error", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)error ?? DBNull.Value });
            update.Parameters.AddWithValue("next", status == "Pending" ? finished + Backoff[attempts - 1] : finished);
            update.Parameters.Add(new NpgsqlParameter("completed", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = finishedRow ? finished : DBNull.Value });
            update.Parameters.AddWithValue("done", finishedRow);
            update.Parameters.AddWithValue("id", item.Id);
            await update.ExecuteNonQueryAsync(cancellationToken);
            BackchannelMetrics.Attempts.Add(1, new KeyValuePair<string, object?>("outcome", status == "Delivered" ? "delivered" : status == "Dead" ? "dead" : "retry"));
            if (status == "Dead")
            {
                LogDead(logger, organization, item.ClientId, error ?? "unknown");
            }
        }

        // Finished rows (no token left) are only kept for the operator to inspect.
        await using (var prune = new NpgsqlCommand("DELETE FROM protocol.backchannel_logout_deliveries WHERE organization_id = @org AND completed_at < @cutoff", connection, transaction))
        {
            prune.Parameters.AddWithValue("org", organization);
            prune.Parameters.AddWithValue("cutoff", now.AddDays(-options.RetentionDays));
            await prune.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new DeliveryRunResult(delivered, retried, dead);
    }

    /// <summary>Null on success. The error is a short code (status or exception type), never the response body or the token.</summary>
    private async Task<string?> PostAsync(string endpoint, string token, BackchannelLogoutOptions options, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(token))
        {
            return "token_missing";
        }

        try
        {
            using var client = httpClients.CreateClient(HttpClientName);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(options.RequestTimeoutSeconds));
            using var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["logout_token"] = token });
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = content };
            request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoStore = true };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent ? null : $"http_{(int)response.StatusCode}";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return "timeout";
        }
        catch (HttpRequestException ex)
        {
            return ex.InnerException is SsrfBlockedException ? "blocked_address" : "connect_failed";
        }
    }

    [LoggerMessage(EventId = 20, Level = LogLevel.Warning, Message = "Back-channel logout failed for organization {OrganizationId}: {ErrorType}")]
    private static partial void LogOrganizationFailed(ILogger logger, Guid organizationId, string errorType);

    [LoggerMessage(EventId = 21, Level = LogLevel.Warning, Message = "Back-channel logout dead-lettered for organization {OrganizationId}, client {ClientId}: {Reason}")]
    private static partial void LogDead(ILogger logger, Guid organizationId, string clientId, string reason);
}

/// <summary>The resolved address of an outbound call is private, loopback or otherwise not routable on the public internet.</summary>
public sealed class SsrfBlockedException(string message) : Exception(message);

/// <summary>
/// Outbound connection guard (AB-16): the name is resolved here and the connection goes to the checked address itself, so a DNS answer cannot change between the check and the connect (rebinding).
/// Redirects are never followed.
/// </summary>
public static class SsrfGuard
{
    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
        {
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = address.GetAddressBytes();
            return (bytes[0] & 0xFE) != 0xFC; // fc00::/7 unique local
        }

        var b = address.GetAddressBytes();
        return !(b[0] == 10
            || (b[0] == 172 && b[1] is >= 16 and <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 100 && b[1] is >= 64 and <= 127)
            || (b[0] == 192 && b[1] == 0 && b[2] == 0)
            || (b[0] == 198 && b[1] is 18 or 19)
            || b[0] >= 224
            || b[0] == 0);
    }

    public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, bool allowPrivate, CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, cancellationToken);
        var allowed = addresses.Where(a => allowPrivate || IsPublic(a)).ToArray();
        if (allowed.Length == 0)
        {
            throw new SsrfBlockedException("The address is not allowed.");
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, context.DnsEndPoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

/// <summary>Runs the delivery every few seconds; never throws into the host.</summary>
internal sealed partial class BackchannelLogoutService(BackchannelLogoutDelivery delivery, Microsoft.Extensions.Options.IOptions<BackchannelLogoutOptions> options, ILogger<BackchannelLogoutService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.Enabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.PollSeconds));
        do
        {
            try
            {
                await delivery.RunOnceAsync(settings, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                LogFailed(logger, ex.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    [LoggerMessage(EventId = 22, Level = LogLevel.Error, Message = "Back-channel logout run failed: {ErrorType}")]
    private static partial void LogFailed(ILogger logger, string errorType);
}

public static class BackchannelLogoutExtensions
{
    /// <summary>Signs the notices the Worker recorded (AS-USR-54); for hosts that hold the signing keys. Needs the protocol module, an <see cref="IOrganizationLister"/> and the organizations' issuers.</summary>
    public static IServiceCollection AddDeletionLogoutSigning(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<DeletionLogoutSigner>();
        services.AddHostedService<DeletionLogoutSchedule>();
        return services;
    }

    /// <summary>Registers the delivery worker. Needs <c>NpgsqlDataSource</c> and an <see cref="IOrganizationLister"/>; for worker hosts only.</summary>
    public static IServiceCollection AddBackchannelLogoutDelivery(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddValidatedOptions<BackchannelLogoutOptions>(BackchannelLogoutOptions.Section);
        services.AddSingleton(TimeProvider.System);
        services.AddHttpClient(BackchannelLogoutDelivery.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(sp => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false,
                ConnectTimeout = TimeSpan.FromSeconds(5),
                ConnectCallback = (context, ct) => SsrfGuard.ConnectAsync(context, sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<BackchannelLogoutOptions>>().Value.AllowPrivateNetworks, ct),
            });
        services.AddSingleton<BackchannelLogoutDelivery>();
        services.AddHostedService<BackchannelLogoutService>();
        return services;
    }
}
