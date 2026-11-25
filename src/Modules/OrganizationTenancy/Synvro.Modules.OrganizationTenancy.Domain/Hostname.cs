using System.Globalization;
using System.Text.RegularExpressions;
using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.OrganizationTenancy.Domain;

/// <summary>A DNS host name bound to an organization: lower-case IDNA (A-label) form, letters-digits-hyphen labels, at least two labels, no IP literal, wildcard, port or path.</summary>
public readonly partial record struct Hostname
{
    private static readonly IdnMapping Idn = new() { UseStd3AsciiRules = true, AllowUnassigned = false };

    private Hostname(string value) => Value = value;

    public string Value { get; }

    [GeneratedRegex("^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$")]
    private static partial Regex Label();

    public static Result<Hostname> Create(string? raw)
    {
        var invalid = Result.Failure<Hostname>(Error.Validation("organization.hostname_invalid", "The hostname is not a valid DNS name with at least two labels."));
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 253 || raw.Any(c => c is ':' or '/' or '*' or '[' or ']' or '@' or '?' or '#' or ' '))
        {
            return invalid;
        }

        string ascii;
        try
        {
            ascii = Idn.GetAscii(raw.Trim()).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return invalid;
        }

        var labels = ascii.Split('.');
        if (labels.Length < 2 || labels.Any(l => !Label().IsMatch(l)) || labels.All(l => l.All(char.IsAsciiDigit)))
        {
            return invalid;
        }

        return Result.Success(new Hostname(ascii));
    }

    public static Hostname FromStored(string value) => new(value);

    public override string ToString() => Value;
}
