namespace Synvro.Modules.ManagementApi.Contracts;

/// <summary>The integration events module 016 publishes (specs/016-management-api/contracts/contracts.md). Their data holds ids only.</summary>
public static class ManagementApiEventTypes
{
    public const string WebhookDeliveryFailed = "webhook.delivery_failed";

    public const string ApiRateLimited = "api.rate_limited";

    public const string ReportRequested = "report.requested";
}

/// <summary>A report was asked for and is to be built. Internal: no webhook subscribes to it.</summary>
public sealed record ReportRequested(Guid ReportId);
