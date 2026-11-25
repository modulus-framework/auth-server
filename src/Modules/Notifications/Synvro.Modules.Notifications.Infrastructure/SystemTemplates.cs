using Synvro.Modules.Notifications.Contracts;

namespace Synvro.Modules.Notifications.Infrastructure;

/// <summary>Built-in English templates, the end of every fallback chain (AS-NTF-05). Other languages are added as organization templates or later as more built-ins.</summary>
public static class SystemTemplates
{
    private static readonly Dictionary<string, TemplateContent> English = new(StringComparer.Ordinal)
    {
        [TemplateKeys.Verification] = new("Verify your email for {{ organization.name }}", "<p>Hello {{ user.display_name }},</p><p>Confirm your email address: <a href=\"{{ link }}\">{{ link }}</a></p><p>The link expires in {{ expires_in_minutes }} minutes.</p>", "Hello {{ user.display_name }},\n\nConfirm your email address: {{ link }}\nThe link expires in {{ expires_in_minutes }} minutes."),
        [TemplateKeys.Reset] = new("Reset your password for {{ organization.name }}", "<p>Hello {{ user.display_name }},</p><p>Reset your password: <a href=\"{{ link }}\">{{ link }}</a></p><p>The link expires in {{ expires_in_minutes }} minutes. If you did not ask for this, ignore this message.</p>", "Hello {{ user.display_name }},\n\nReset your password: {{ link }}\nThe link expires in {{ expires_in_minutes }} minutes. If you did not ask for this, ignore this message."),
        [TemplateKeys.LoginAlert] = new("New sign-in to {{ organization.name }}", "<p>Hello {{ user.display_name }},</p><p>A sign-in happened at {{ time }} from {{ ip }} ({{ device }}). If it was not you, change your password.</p>", "Hello {{ user.display_name }},\n\nA sign-in happened at {{ time }} from {{ ip }} ({{ device }}). If it was not you, change your password."),
        [TemplateKeys.MfaChange] = new("Your second factor changed", "<p>Hello {{ user.display_name }},</p><p>{{ change }} at {{ time }}. If it was not you, contact your administrator.</p>", "Hello {{ user.display_name }},\n\n{{ change }} at {{ time }}. If it was not you, contact your administrator."),
        [TemplateKeys.Suspension] = new("Your account is suspended", "<p>Hello {{ user.display_name }},</p><p>Your account at {{ organization.name }} was suspended at {{ time }}. Contact your administrator.</p>", "Hello {{ user.display_name }},\n\nYour account at {{ organization.name }} was suspended at {{ time }}. Contact your administrator."),
        [TemplateKeys.SecurityAlert] = new("Security alert for {{ organization.name }}", "<p>Hello {{ user.display_name }},</p><p>{{ event }} at {{ time }}.</p>", "Hello {{ user.display_name }},\n\n{{ event }} at {{ time }}."),
        [TemplateKeys.Enrollment] = new("You are invited to {{ organization.name }}", "<p>Hello {{ user.display_name }},</p><p>Finish setting up your account: <a href=\"{{ link }}\">{{ link }}</a></p><p>The link expires in {{ expires_in_minutes }} minutes.</p>", "Hello {{ user.display_name }},\n\nFinish setting up your account: {{ link }}\nThe link expires in {{ expires_in_minutes }} minutes."),
        [TemplateKeys.DeviceRequest] = new("Approve a new device for {{ organization.name }}", "<p>Hello {{ user.display_name }},</p><p>A device ({{ device }}) asks to sign in. Code: <b>{{ code }}</b>. It expires in {{ expires_in_minutes }} minutes.</p>", "Hello {{ user.display_name }},\n\nA device ({{ device }}) asks to sign in. Code: {{ code }}. It expires in {{ expires_in_minutes }} minutes."),
    };

    public static TemplateContent? Find(string key, string locale) => locale == "en" && English.TryGetValue(key, out var content) ? content : null;
}
