using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.ManagementApi.Domain;

/// <summary>A webhook's address and subscriptions as accepted: the address as given, the events once each, in ordinal order.</summary>
public sealed record WebhookDefinition(string Url, IReadOnlyList<string> Events);

/// <summary>
/// What a webhook may be (FR-API-005). The events are an allow-list of an organization's own objects, by exact name (spec 016 section 9): no wildcard, and none of the internal events
/// (provisioning, invitations, recovery, mail). Whether the address is reachable is judged again at delivery, after the name is resolved (AB-16).
/// </summary>
public static class WebhookRules
{
    public const int MaxUrlLength = 2000;

    public static IReadOnlySet<string> Events { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "application.created", "application.secret_revoked", "application.secret_rotated", "application.updated",
        "consent.granted", "consent.revoked",
        "key.revoked", "key.rotated",
        "organization.settings_changed", "organization.status_changed",
        "role.assigned", "role.created", "role.deleted", "role.unassigned", "role.updated",
        "user.created", "user.deleted", "user.locked", "user.updated",
    };

    public static Result<WebhookDefinition> Check(string? url, IReadOnlyList<string>? events)
    {
        if (url is not { Length: > 0 and <= MaxUrlLength } || !Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps
            || address.UserInfo.Length > 0 || address.Fragment.Length > 0 || address.IdnHost.TrimEnd('.') is var host && (host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal)))
        {
            return Result.Failure<WebhookDefinition>(Error.Validation("webhook.url_invalid", "The address must be an https URL without credentials or a fragment, at most 2000 characters."));
        }

        if (events is not { Count: > 0 })
        {
            return Result.Failure<WebhookDefinition>(Error.Validation("webhook.events_required", "At least one event is required."));
        }

        return events.Any(e => e is null || !Events.Contains(e))
            ? Result.Failure<WebhookDefinition>(Error.Validation("webhook.event_unknown", "An event is not one a webhook can subscribe to."))
            : Result.Success(new WebhookDefinition(url, [.. events.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]));
    }
}
