using System.Text.RegularExpressions;
using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.OrganizationTenancy.Domain;

/// <summary>The short unique name of an organization: <c>^[a-z][a-z0-9-]{2,30}[a-z0-9]$</c>, and not reserved (FR-RLM-001, FR-RLM-008).</summary>
public readonly partial record struct Slug
{
    private Slug(string value) => Value = value;

    public string Value { get; }

    [GeneratedRegex("^[a-z][a-z0-9-]{2,30}[a-z0-9]$")]
    private static partial Regex Pattern();

    public static Result<Slug> Create(string? raw, Func<string, bool> isReserved)
    {
        ArgumentNullException.ThrowIfNull(isReserved);
        if (raw is null || !Pattern().IsMatch(raw))
        {
            return Result.Failure<Slug>(Error.Validation("organization.slug_invalid", "The slug must be 4-32 characters: lower-case letters, digits and hyphens, starting with a letter and not ending with a hyphen."));
        }

        return isReserved(raw)
            ? Result.Failure<Slug>(Error.Validation("organization.slug_reserved", "This slug is reserved."))
            : Result.Success(new Slug(raw));
    }

    /// <summary>Rehydration from storage: the value was validated when it was created.</summary>
    public static Slug FromStored(string value) => new(value);

    public override string ToString() => Value;
}
