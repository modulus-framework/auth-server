using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Infrastructure.Configuration;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.Modules.ManagementApi.Domain;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.ManagementApi.Infrastructure;

/// <summary><see cref="Error"/> is null when the receiver answered with success; otherwise a short code, never text from the receiver.</summary>
public sealed record WebhookSendResult(int? StatusCode, string? Error);

public interface IWebhookSender
{
    Task<WebhookSendResult> SendAsync(string url, byte[] body, long timestamp, string signature, CancellationToken cancellationToken);
}

public interface IWebhookSecretReader
{
    Task<string> ReadAsync(string reference, CancellationToken cancellationToken);
}

internal sealed class VaultWebhookSecretReader(ISecretResolver resolver) : IWebhookSecretReader
{
    public Task<string> ReadAsync(string reference, CancellationToken cancellationToken) => resolver.ResolveAsync(reference, cancellationToken);
}

/// <summary>
/// The only way a webhook leaves the system (AB-16): the address is resolved and judged at connect, redirects and proxies are refused, the answer must come within 10 seconds, and its body is
/// not read.
/// </summary>
public sealed class HttpWebhookSender : IWebhookSender, IDisposable
{
    private readonly HttpClient _client;

    public HttpWebhookSender(bool allowPrivateNetworks) => _client = new HttpClient(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(1),
        ConnectCallback = (context, ct) => SsrfGuard.ConnectAsync(context, allowPrivateNetworks, ct),
    })
    { Timeout = TimeSpan.FromSeconds(10) };

    public async Task<WebhookSendResult> SendAsync(string url, byte[] body, long timestamp, string signature, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Add("Synvro-Webhook-Timestamp", timestamp.ToString(CultureInfo.InvariantCulture));
        request.Headers.Add("Synvro-Webhook-Signature", signature);
        if (CorrelationOf(body) is { } correlation)
        {
            request.Headers.TryAddWithoutValidation(CorrelationId.HeaderName, correlation);
        }
        try
        {
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var code = (int)response.StatusCode;
            return new WebhookSendResult(code, response.IsSuccessStatusCode ? null : "http_" + code.ToString(CultureInfo.InvariantCulture));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new WebhookSendResult(null, "timeout");
        }
        catch (HttpRequestException e)
        {
            return new WebhookSendResult(null, e.InnerException is SsrfBlockedException ? "address_blocked" : "connection_failed");
        }
    }

    /// <summary>The id that ties the delivery to what caused it (FR-FND-004), as the envelope states it.</summary>
    private static string? CorrelationOf(byte[] body)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.TryGetProperty("correlationId", out var id) && id.GetString() is { } text && !text.Any(char.IsControl) ? text : null;
    }

    public void Dispose() => _client.Dispose();
}

/// <summary>Sends the due deliveries of one organization. No database transaction stays open during a call. Logs carry ids and codes only.</summary>
public sealed partial class WebhookDeliveryProcessor(PostgresWebhookSendStore queue, IWebhookSender sender, IWebhookSecretReader secrets, TimeProvider clock, ILogger<WebhookDeliveryProcessor> logger)
{
    /// <summary>A small batch: one organization's slow receivers must not hold back the others for long (AB-19).</summary>
    private const int Batch = 10;

    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    public async Task RunOrganizationAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        foreach (var claim in await queue.ClaimAsync(organizationId, clock.GetUtcNow(), Lease, Batch, WebhookRetry.MaxAttempts, cancellationToken))
        {
            var result = await SendAsync(claim, cancellationToken);
            var now = clock.GetUtcNow();
            var delay = result.Error is null ? null : WebhookRetry.DelayAfter(claim.Attempts);
            var status = result.Error is null ? "Delivered" : delay is null ? "DeadLettered" : "Failed";
            await queue.CompleteAsync(organizationId, claim, status, result.StatusCode, result.Error, now, delay is { } wait ? now + wait : null, cancellationToken);
            if (result.Error is not null)
            {
                LogFailed(logger, organizationId, claim.WebhookId, claim.Id, claim.Attempts, result.Error, status);
            }
        }
    }

    private async Task<WebhookSendResult> SendAsync(ClaimedWebhookDelivery claim, CancellationToken cancellationToken)
    {
        try
        {
            var secret = Encoding.UTF8.GetBytes(await secrets.ReadAsync(claim.SecretRef, cancellationToken));
            var timestamp = clock.GetUtcNow().ToUnixTimeSeconds();
            return await sender.SendAsync(claim.Url, claim.Body, timestamp, WebhookSignature.Sign(secret, timestamp, claim.Body), cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new WebhookSendResult(null, "secret_unavailable");
        }
    }

    [LoggerMessage(EventId = 60, Level = LogLevel.Warning, Message = "Webhook delivery {DeliveryId} of webhook {WebhookId}, organization {OrganizationId}, attempt {Attempts} failed: {Code}; {Status}")]
    private static partial void LogFailed(ILogger logger, Guid organizationId, Guid webhookId, Guid deliveryId, int attempts, string code, string status);
}

internal sealed partial class WebhookDeliveryService(IServiceProvider services, IOrganizationLister organizations, ILogger<WebhookDeliveryService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (services.GetService<ISecretResolver>() is not { } resolver)
        {
            LogIdle(logger);
            return;
        }

        using var sender = new HttpWebhookSender(allowPrivateNetworks: false);
        var processor = new WebhookDeliveryProcessor(services.GetRequiredService<PostgresWebhookSendStore>(), sender, new VaultWebhookSecretReader(resolver),
            services.GetRequiredService<TimeProvider>(), services.GetRequiredService<ILogger<WebhookDeliveryProcessor>>());
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            try
            {
                foreach (var organization in await organizations.ListIdsAsync(stoppingToken))
                {
                    try
                    {
                        await processor.RunOrganizationAsync(organization, stoppingToken);
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        LogOrganizationFailed(logger, organization, e.GetType().Name);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                LogPassFailed(logger, e.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    [LoggerMessage(EventId = 61, Level = LogLevel.Warning, Message = "No secret store is configured: webhooks are not sent")]
    private static partial void LogIdle(ILogger logger);

    [LoggerMessage(EventId = 62, Level = LogLevel.Error, Message = "Webhook delivery of organization {OrganizationId} failed: {ErrorType}")]
    private static partial void LogOrganizationFailed(ILogger logger, Guid organizationId, string errorType);

    [LoggerMessage(EventId = 63, Level = LogLevel.Error, Message = "Webhook delivery pass failed: {ErrorType}")]
    private static partial void LogPassFailed(ILogger logger, string errorType);
}
