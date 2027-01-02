namespace Synvro.Modules.Notifications.Contracts;

/// <summary>Template keys of the system templates (FR-NTF-003).</summary>
public static class TemplateKeys
{
    public const string Verification = "verification";
    public const string Reset = "reset";
    public const string LoginAlert = "login-alert";
    public const string MfaChange = "mfa-change";
    public const string Suspension = "suspension";
    public const string SecurityAlert = "security-alert";

    /// <summary>A change to a person's own account that is no security matter.</summary>
    public const string AccountNotice = "account-notice";
    public const string Enrollment = "enrollment";
    public const string DeviceRequest = "device-request";

    /// <summary>An invitation to a unit (FR-ORG-002).</summary>
    public const string UnitInvitation = "unit-invitation";

    /// <summary>The deletion notice to an organization's owners (FR-RLM-012). Platform only: sent through the platform's mail server with the built-in text; an organization can neither change it nor redirect it.</summary>
    public const string OrganizationDeletion = "organization-deletion";
}

/// <summary>One message to send. <c>Variables</c> may hold links and tokens: they are stored encrypted and purged once sent or expired (FR-NTF-004).</summary>
public sealed record NotificationRequest(Guid OrganizationId, string TemplateKey, string Locale, string Recipient, string DedupeKey, IReadOnlyDictionary<string, string> Variables);

/// <summary>Queues messages for delivery (FR-NTF-002). Idempotent per organization, template, recipient and dedupe key (AS-NTF-03).</summary>
public interface INotificationSender
{
    /// <summary>True when queued, false when the same message was already queued.</summary>
    Task<bool> EnqueueAsync(NotificationRequest request, CancellationToken cancellationToken);
}

/// <summary>Subject and bodies of one template in one locale (FR-NTF-003). Bodies use the sandboxed Liquid subset; see <c>TemplateRules</c> for what is allowed.</summary>
public sealed record TemplateContent(string Subject, string BodyHtml, string? BodyText);

public sealed record SavedTemplate(string Key, string Locale, int Version, TemplateContent Content, bool IsSystem);

/// <summary>Saved, or rejected with reasons that name the offending variable, filter or tag (the API maps rejection to 422, AS-NTF-04).</summary>
public sealed record TemplateSaveResult(SavedTemplate? Saved, IReadOnlyList<string> Errors)
{
    public bool Succeeded => Saved is not null;
}

/// <summary>Result of rendering a draft with sample values. Never sent.</summary>
public sealed record TemplatePreview(string Subject, string BodyHtml, string? BodyText);

/// <summary>
/// The only way other modules (019) read or write templates; they never touch the <c>notify</c> schema. Every call is scoped to one organization. Saving creates a new immutable version.
/// </summary>
public interface ITemplateStore
{
    /// <summary>The organization's own current template, or the built-in system template when it has none for that exact locale; null when neither exists.</summary>
    Task<SavedTemplate?> GetAsync(Guid organizationId, string key, string locale, CancellationToken cancellationToken);

    Task<TemplateSaveResult> SaveAsync(Guid organizationId, string key, string locale, TemplateContent content, Guid? actorId, CancellationToken cancellationToken);

    /// <summary>Validates and renders a draft with sample values; rejected drafts return their errors.</summary>
    Task<(TemplatePreview? Preview, IReadOnlyList<string> Errors)> PreviewAsync(string key, TemplateContent content, CancellationToken cancellationToken);
}

/// <summary>One row of notification history (FR-NTF-004): metadata only. There is deliberately no recipient, token, link or body here.</summary>
public sealed record NotificationHistoryEntry(Guid Id, string TemplateKey, string Locale, string Status, int Attempts, DateTimeOffset CreatedAt, DateTimeOffset? SentAt, string? ErrorCode);

/// <summary>Reads the history of one organization, newest first (FR-NTF-004).</summary>
public interface INotificationHistory
{
    Task<IReadOnlyList<NotificationHistoryEntry>> ListAsync(Guid organizationId, int limit, CancellationToken cancellationToken);
}
