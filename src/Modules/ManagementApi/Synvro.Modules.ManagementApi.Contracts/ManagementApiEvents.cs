namespace Synvro.Modules.ManagementApi.Contracts;

/// <summary>The integration events module 016 publishes (specs/016-management-api/contracts/contracts.md). Their data holds ids only.</summary>
public static class ManagementApiEventTypes
{
    public const string WebhookDeliveryFailed = "webhook.delivery_failed";

    public const string ApiRateLimited = "api.rate_limited";
}
