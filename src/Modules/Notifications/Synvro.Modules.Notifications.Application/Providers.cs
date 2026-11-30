namespace Synvro.Modules.Notifications.Application;

/// <summary>A message ready for a provider. Never logged.</summary>
public sealed record OutgoingMessage(Guid OrganizationId, string Recipient, string Subject, string BodyHtml, string? BodyText, bool PlatformOnly = false);

/// <summary>Result of one send. <c>Code</c> is a short machine code (for example <c>timeout</c>, <c>smtp_550</c>), never recipient or content.</summary>
public sealed record ChannelResult(bool Succeeded, bool Permanent, string? Code)
{
    public static ChannelResult Success { get; } = new(true, false, null);

    public static ChannelResult Transient(string code) => new(false, false, code);

    public static ChannelResult PermanentFailure(string code) => new(false, true, code);
}

/// <summary>A delivery provider (FR-NTF-001): SMTP first, SMS or push later. It must not throw for expected failures; unexpected exceptions count as transient.</summary>
public interface INotificationChannel
{
    Task<ChannelResult> SendAsync(OutgoingMessage message, CancellationToken cancellationToken);
}

public sealed record RenderedMessage(string Subject, string BodyHtml, string? BodyText);

/// <summary>
/// Renders a template for a locale (FR-NTF-003, module task T011). The renderer owns the fallback chain <c>locale, organization default, en</c> and returns null when no template
/// exists, which dead-letters the delivery (a retry cannot fix it).
/// </summary>
public interface IMessageRenderer
{
    Task<RenderedMessage?> RenderAsync(Guid organizationId, string templateKey, string locale, IReadOnlyDictionary<string, string> variables, CancellationToken cancellationToken);
}

/// <summary>Delay after a failed attempt: 1 minute, 5 minutes, 30 minutes, then 2 hours; at most 8 attempts in total.</summary>
public static class RetrySchedule
{
    public const int MaxAttempts = 8;

    private static readonly TimeSpan[] Delays = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2)];

    /// <summary>Delay before the next attempt after attempt number <paramref name="attempts"/> failed, or null when no attempts are left.</summary>
    public static TimeSpan? DelayAfter(int attempts) => attempts >= MaxAttempts ? null : Delays[Math.Min(Math.Max(attempts, 1), Delays.Length) - 1];
}

public enum SmtpSecurity
{
    None,
    StartTls,
    Tls,
}

/// <summary>Connection settings for one SMTP server. <c>PasswordRef</c> is an OpenBao reference, never the secret itself.</summary>
public sealed record EmailSettings(string Host, int Port, SmtpSecurity Security, string? Username, string? PasswordRef, string FromAddress, string? FromName);

/// <summary>The organization's own SMTP override (FR-NTF-001), when it has an enabled one.</summary>
public interface IEmailSettingsStore
{
    Task<EmailSettings?> FindEnabledAsync(Guid organizationId, CancellationToken cancellationToken);
}
