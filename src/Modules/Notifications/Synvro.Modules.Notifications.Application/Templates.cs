using System.Text.RegularExpressions;
using Synvro.Modules.Notifications.Contracts;

namespace Synvro.Modules.Notifications.Application;

/// <summary>What a template may use (FR-NTF-003, AS-NTF-04): variables per template key, a fixed filter set and a fixed tag set. Everything else is rejected at save.</summary>
public static partial class TemplateRules
{
    public static readonly IReadOnlySet<string> Filters = new HashSet<string>(["escape", "upcase", "downcase", "truncate", "default"], StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> Tags = new HashSet<string>(["if", "elsif", "else", "endif", "unless", "endunless", "comment", "endcomment"], StringComparer.Ordinal);

    public const int MaxSubject = 200;

    public const int MaxBody = 100_000;

    private static readonly string[] Common = ["organization.name", "user.display_name"];

    private static readonly Dictionary<string, string[]> PerKey = new(StringComparer.Ordinal)
    {
        [TemplateKeys.Verification] = ["link", "expires_in_minutes"],
        [TemplateKeys.Reset] = ["link", "expires_in_minutes"],
        [TemplateKeys.LoginAlert] = ["ip", "time", "device"],
        [TemplateKeys.MfaChange] = ["change", "time"],
        [TemplateKeys.Suspension] = ["time"],
        [TemplateKeys.SecurityAlert] = ["event", "time"],
        [TemplateKeys.AccountNotice] = ["event", "time"],
        [TemplateKeys.Enrollment] = ["link", "expires_in_minutes"],
        [TemplateKeys.DeviceRequest] = ["device", "code", "expires_in_minutes"],
        [TemplateKeys.UnitInvitation] = ["link", "expires_in_minutes"],
    };

    /// <summary>Templates only the platform words and sends (<see cref="TemplateKeys.OrganizationDeletion"/>): no organization reads, saves or previews them, so they are not among <see cref="Keys"/>.</summary>
    private static readonly Dictionary<string, string[]> PlatformOnly = new(StringComparer.Ordinal)
    {
        [TemplateKeys.OrganizationDeletion] = ["erase_not_before"],
    };

    public static bool IsPlatformOnly(string key) => PlatformOnly.ContainsKey(key);

    /// <summary>True for a key an organization may work with.</summary>
    public static bool IsKnownKey(string key) => PerKey.ContainsKey(key);

    public static IEnumerable<string> Keys => PerKey.Keys;

    /// <summary>Dotted variable names a template of this key may print or test; null for an unknown key.</summary>
    public static IReadOnlySet<string>? AllowedVariables(string key) =>
        PerKey.TryGetValue(key, out var own) || PlatformOnly.TryGetValue(key, out own) ? new HashSet<string>(Common.Concat(own), StringComparer.Ordinal) : null;

    /// <summary>Lower-cased BCP 47 tag, or null when it is not one (for example <c>fr</c>, <c>pt-br</c>).</summary>
    public static string? NormalizeLocale(string? locale) => locale is { Length: <= 35 } && LocalePattern().IsMatch(locale) ? locale.ToLowerInvariant() : null;

    /// <summary>The order in which locales are tried (AS-NTF-05): the user's locale, then its language, then the organization default (and its language), then <c>en</c>.</summary>
    public static IReadOnlyList<string> LocaleChain(string? userLocale, string? organizationDefault)
    {
        var chain = new List<string>();
        foreach (var locale in new[] { NormalizeLocale(userLocale), NormalizeLocale(organizationDefault), "en" })
        {
            if (locale is null)
            {
                continue;
            }

            chain.Add(locale);
            var dash = locale.IndexOf('-', StringComparison.Ordinal);
            if (dash > 0)
            {
                chain.Add(locale[..dash]);
            }
        }

        return [.. chain.Distinct(StringComparer.Ordinal)];
    }

    [GeneratedRegex("^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$")]
    private static partial Regex LocalePattern();
}

/// <summary>The organization's default notification language. No organization setting holds it yet (spec 003 open question), so the default is none and the chain ends in <c>en</c>.</summary>
public interface IOrganizationDefaultLocale
{
    Task<string?> GetAsync(Guid organizationId, CancellationToken cancellationToken);
}

public sealed record StoredTemplate(int Version, TemplateContent Content);

public interface ITemplateRepository
{
    Task<StoredTemplate?> FindCurrentAsync(Guid organizationId, string key, string locale, CancellationToken cancellationToken);

    /// <summary>Adds the next immutable version (creating the template on first save) and returns its number.</summary>
    Task<int> SaveVersionAsync(Guid organizationId, string key, string locale, TemplateContent content, Guid? actorId, DateTimeOffset now, CancellationToken cancellationToken);
}
