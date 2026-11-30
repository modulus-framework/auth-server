using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Synvro.Modules.Notifications.Application;


namespace Synvro.Modules.Notifications.Infrastructure;

public readonly record struct DeliveryRunSummary(int Sent, int Retried, int Dead)
{
    public static DeliveryRunSummary operator +(DeliveryRunSummary a, DeliveryRunSummary b) => new(a.Sent + b.Sent, a.Retried + b.Retried, a.Dead + b.Dead);
}

public static class NotificationMetrics
{
    public static readonly Meter Meter = new("Synvro.Notifications");
    public static readonly Counter<long> Attempts = Meter.CreateCounter<long>("synvro.notifications.attempts.total", description: "Delivery attempts by outcome (sent, retry, dead)");
    public static readonly Counter<long> DeadLettered = Meter.CreateCounter<long>("synvro.notifications.dead_lettered.total", description: "Messages that exhausted their attempts or can never succeed; alert on any increase");
}

/// <summary>
/// Sends the due deliveries of one organization (FR-NTF-002). Claim, send and record are separate steps so no database transaction stays open during the network call;
/// idempotency comes from the attempt counter taken at claim time. Logs carry ids and codes only, never recipients, links or tokens.
/// </summary>
public sealed partial class DeliveryProcessor(IDeliveryStore store, IPayloadSealer sealer, IMessageRenderer renderer, INotificationChannel channel, TimeProvider clock, ILogger<DeliveryProcessor> logger)
{
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    public async Task<DeliveryRunSummary> RunOrganizationAsync(Guid organizationId, int batch, CancellationToken cancellationToken)
    {
        var claimed = await store.ClaimDueAsync(organizationId, clock.GetUtcNow(), Lease, batch, cancellationToken);
        var summary = default(DeliveryRunSummary);
        foreach (var item in claimed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await SendAsync(organizationId, item, cancellationToken);
            var now = clock.GetUtcNow();
            DeliveryOutcome outcome;
            DateTimeOffset? next = null;
            if (result.Succeeded)
            {
                outcome = DeliveryOutcome.Sent;
            }
            else if (result.Permanent || RetrySchedule.DelayAfter(item.Attempts) is null)
            {
                outcome = DeliveryOutcome.DeadLetter;
            }
            else
            {
                outcome = DeliveryOutcome.Retry;
                next = now + RetrySchedule.DelayAfter(item.Attempts)!.Value;
            }

            if (!await store.CompleteAsync(organizationId, item.Id, item.Attempts, outcome, next, result.Code, item.TemplateKey, now, cancellationToken))
            {
                LogSkipped(logger, organizationId, item.Id);
                continue;
            }

            NotificationMetrics.Attempts.Add(1, new KeyValuePair<string, object?>("outcome", outcome == DeliveryOutcome.Sent ? "sent" : outcome == DeliveryOutcome.Retry ? "retry" : "dead"));
            switch (outcome)
            {
                case DeliveryOutcome.Sent:
                    summary += new DeliveryRunSummary(1, 0, 0);
                    LogSent(logger, organizationId, item.Id, item.TemplateKey, item.Attempts);
                    break;
                case DeliveryOutcome.Retry:
                    summary += new DeliveryRunSummary(0, 1, 0);
                    LogRetry(logger, organizationId, item.Id, item.TemplateKey, item.Attempts, result.Code ?? "unknown");
                    break;
                default:
                    summary += new DeliveryRunSummary(0, 0, 1);
                    NotificationMetrics.DeadLettered.Add(1);
                    LogDead(logger, organizationId, item.Id, item.TemplateKey, item.Attempts, result.Code ?? "unknown");
                    break;
            }
        }

        return summary;
    }

    private async Task<ChannelResult> SendAsync(Guid organizationId, ClaimedDelivery item, CancellationToken cancellationToken)
    {
        QueuedPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<QueuedPayload>(sealer.Open(organizationId, item.Payload));
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or JsonException or ArgumentException)
        {
            return ChannelResult.PermanentFailure("payload_unreadable");
        }

        if (payload is null)
        {
            return ChannelResult.PermanentFailure("payload_unreadable");
        }

        try
        {
            var rendered = await renderer.RenderAsync(organizationId, item.TemplateKey, item.Locale, payload.Variables, cancellationToken);
            if (rendered is null)
            {
                return ChannelResult.PermanentFailure("template_missing");
            }

            return await channel.SendAsync(new OutgoingMessage(organizationId, payload.Recipient, rendered.Subject, rendered.BodyHtml, rendered.BodyText, TemplateRules.IsPlatformOnly(item.TemplateKey)), cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ChannelResult.Transient("timeout");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ChannelResult.Transient("provider_error");
        }
    }

    [LoggerMessage(EventId = 30, Level = LogLevel.Information, Message = "Notification {DeliveryId} ({TemplateKey}) of organization {OrganizationId} sent on attempt {Attempts}")]
    private static partial void LogSent(ILogger logger, Guid organizationId, Guid deliveryId, string templateKey, int attempts);

    [LoggerMessage(EventId = 31, Level = LogLevel.Warning, Message = "Notification {DeliveryId} ({TemplateKey}) of organization {OrganizationId} failed on attempt {Attempts}: {Code}; will retry")]
    private static partial void LogRetry(ILogger logger, Guid organizationId, Guid deliveryId, string templateKey, int attempts, string code);

    [LoggerMessage(EventId = 32, Level = LogLevel.Error, Message = "ALERT notification dead-lettered: {DeliveryId} ({TemplateKey}) of organization {OrganizationId} after {Attempts} attempts: {Code}")]
    private static partial void LogDead(ILogger logger, Guid organizationId, Guid deliveryId, string templateKey, int attempts, string code);

    [LoggerMessage(EventId = 33, Level = LogLevel.Warning, Message = "Notification {DeliveryId} of organization {OrganizationId} was taken over by another worker; result not recorded")]
    private static partial void LogSkipped(ILogger logger, Guid organizationId, Guid deliveryId);
}
