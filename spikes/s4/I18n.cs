using System.Globalization;

namespace Synvro.Spikes.S4;

/// <summary>Message catalog shared by server-rendered pages and SPAs (JSON per locale, flat keys). Missing keys never reach users.</summary>
public sealed class Catalog(Dictionary<string, Dictionary<string, string>> locales, string organizationDefault)
{
    private static readonly HashSet<string> Rtl = new(StringComparer.OrdinalIgnoreCase) { "ar", "he", "fa", "ur" };

    public static string Direction(string locale) => Rtl.Contains(locale.Split('-')[0]) ? "rtl" : "ltr";

    /// <summary>Order from the spike plan: user preference, Accept-Language, organization default, en. Only locales that have a catalog are eligible.</summary>
    public string Negotiate(string? userPreference, string? acceptLanguage)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(userPreference))
        {
            candidates.Add(userPreference);
        }

        candidates.AddRange((acceptLanguage ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => (Tag: p.Split(';')[0].Trim(), Q: p.Contains("q=", StringComparison.Ordinal) ? double.Parse(p[(p.IndexOf("q=", StringComparison.Ordinal) + 2)..], CultureInfo.InvariantCulture) : 1.0))
            .OrderByDescending(x => x.Q).Select(x => x.Tag));
        candidates.Add(organizationDefault);
        candidates.Add("en");
        foreach (var c in candidates)
        {
            if (locales.ContainsKey(c))
            {
                return c;
            }

            var language = c.Split('-')[0];
            if (locales.ContainsKey(language))
            {
                return language;
            }
        }

        return "en";
    }

    /// <summary>Lookup with fallback locale then en; an unknown key returns an empty string and is reported, never the key.</summary>
    public string Get(string locale, string key, List<string>? missing = null)
    {
        foreach (var l in new[] { locale, locale.Split('-')[0], organizationDefault, "en" })
        {
            if (locales.TryGetValue(l, out var m) && m.TryGetValue(key, out var v))
            {
                return v;
            }
        }

        missing?.Add(key);
        return string.Empty;
    }

    public static string Pseudo(string s) => "[" + string.Concat(s.Select(c => c switch { 'a' => 'á', 'e' => 'é', 'i' => 'í', 'o' => 'ó', 'u' => 'ú', _ => c })) + "~~]";
}
