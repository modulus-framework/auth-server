using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.Authorization.Domain;

/// <summary>
/// A permission an organization registers for its applications and resources (FR-AZ-006, spec 013 section 9). Named <c>&lt;resource&gt;.&lt;action&gt;</c>; a custom role may hold it, and RBAC
/// answers for it as for a catalogue permission. Not part of the code catalogue, so it never grants an organization anything it could not already grant.
/// </summary>
public sealed record PermissionRegistration(string Key, string? Description, Guid? ApplicationId)
{
    /// <summary>Permissions registered by one organization (spec 013 section 9).</summary>
    public const int MaxPerOrganization = 200;

    public const int MaxDescriptionLength = 200;

    /// <summary>The name of the permission that is always refused as an application permission: the evaluate scope is not one (FR-AZ-004).</summary>
    public const string EvaluateScope = "authz.evaluate";

    private const int MaxPartLength = 48;

    /// <summary>Validates a key and the rest of a registration. Nothing is stored when it fails.</summary>
    public static Result<PermissionRegistration> Create(string? key, string? description, Guid? applicationId)
    {
        if (!IsWellFormed(key))
        {
            return Result.Failure<PermissionRegistration>(Error.Validation("permission.key_invalid", "A permission key is <resource>.<action>: lower-case letters, digits, _ or - in each part, one dot, each part at most 48 characters, not a catalogue permission."));
        }

        if (description is not null && description.Length > MaxDescriptionLength)
        {
            return Result.Failure<PermissionRegistration>(Error.Validation("permission.description_invalid", $"A description is at most {MaxDescriptionLength} characters."));
        }

        return Result.Success(new PermissionRegistration(key!, string.IsNullOrWhiteSpace(description) ? null : description.Trim(), applicationId));
    }

    /// <summary>Whether a key has the form, and is not one the code defines. Catalogue permissions and the evaluate scope are never application permissions.</summary>
    public static bool IsWellFormed(string? key)
    {
        if (string.IsNullOrEmpty(key) || key == EvaluateScope || PermissionCatalogue.Exists(key))
        {
            return false;
        }

        var parts = key.Split('.');
        return parts.Length == 2 && parts.All(IsPart);
    }

    private static bool IsPart(string part) =>
        part.Length is > 0 and <= MaxPartLength
        && char.IsAsciiLetterLower(part[0])
        && part.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_' || c == '-');
}
