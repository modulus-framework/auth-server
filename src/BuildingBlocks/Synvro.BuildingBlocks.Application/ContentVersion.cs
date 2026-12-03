using System.Security.Cryptography;
using System.Text;

namespace Synvro.BuildingBlocks.Application;

/// <summary>
/// The version of a set that has no row of its own to count changes (a subject's roles, the reserved slugs): the fingerprint of what it holds, as a quoted <c>ETag</c>.
/// Order does not matter. The caller compares it with <c>If-Match</c> under a lock on the set.
/// </summary>
public static class ContentVersion
{
    public static string Of(IEnumerable<string> entries)
    {
        var text = string.Join('\n', entries.Order(StringComparer.Ordinal));
        return "\"" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 16)) + "\"";
    }

    public static bool Matches(string ifMatch, IEnumerable<string> entries)
    {
        ArgumentNullException.ThrowIfNull(ifMatch);
        var value = ifMatch.Trim();
        return string.Equals(value.StartsWith("W/", StringComparison.Ordinal) ? value[2..] : value, Of(entries), StringComparison.Ordinal);
    }
}
