using System.Text.Json;
using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.Applications.Domain;

/// <summary>
/// A scope an organization has registered (FR-APP-005, <c>docs/requirements/proposal-scopes.md</c>): a name that applications and resources may be given, with the text the consent screen shows
/// and whether a person must approve it there.
/// </summary>
public sealed class ScopeRecord
{
    private static readonly IReadOnlyList<ScopeClaim> NoClaims = [];

    public const int MaxDisplayNameLength = 100;
    public const int MaxDescriptionLength = 500;
    public const int MaxRequiredPermissions = 20;

    /// <summary>The scope a resource server needs for the evaluate API (module 013, FR-AZ-004): the product's own, so no organization registers it.</summary>
    private const string Evaluate = "authz.evaluate";

    /// <summary>The scopes the product gives a meaning to. Listed with every organization's scopes; never created, changed or deleted.</summary>
    public static readonly IReadOnlyList<string> BuiltIn =
        [AccountAccess.Scope, AdminAccess.Scope, Evaluate, "email", "groups", "offline_access", "openid", "permissions", "profile", "roles"];

    private ScopeRecord(Guid id, Guid organizationId, string name, string? displayName, string? description, bool consentRequired, int rowVersion)
    {
        Id = id;
        OrganizationId = organizationId;
        Name = name;
        DisplayName = displayName;
        Description = description;
        ConsentRequired = consentRequired;
        RowVersion = rowVersion;
    }

    public Guid Id { get; }

    public Guid OrganizationId { get; }

    public string Name { get; }

    public string? DisplayName { get; private set; }

    public string? Description { get; private set; }

    /// <summary>A person must approve this scope on the consent screen, whatever the application's consent mode.</summary>
    public bool ConsentRequired { get; private set; }

    public int RowVersion { get; private set; }

    /// <summary>The claims this scope adds to tokens, at most <see cref="ScopeClaim.MaxPerScope"/>.</summary>
    public IReadOnlyList<ScopeClaim> Claims { get; private set; } = NoClaims;

    /// <summary>
    /// A person is granted the scope only while holding at least one of these permissions; empty means everyone the application serves (<c>proposal-scopes.md</c> point 6).
    /// </summary>
    public IReadOnlyList<string> RequiredPermissions { get; private set; } = [];

    /// <summary>Replaces the list. Whether the keys are registered is the caller's question.</summary>
    public Result SetRequiredPermissions(IReadOnlyList<string> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var distinct = keys.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (distinct.Length > MaxRequiredPermissions || distinct.Any(string.IsNullOrWhiteSpace))
        {
            return Result.Failure(Error.Validation("scope.permissions_invalid", $"A scope names at most {MaxRequiredPermissions} permissions, each by its key."));
        }

        RequiredPermissions = distinct;
        return Result.Success();
    }

    /// <summary>Replaces the mappings. One claim name appears once.</summary>
    public Result SetClaims(IReadOnlyList<ScopeClaim> claims)
    {
        ArgumentNullException.ThrowIfNull(claims);
        if (claims.Count > ScopeClaim.MaxPerScope)
        {
            return Result.Failure(ScopeClaim.OverLimit());
        }

        if (claims.Select(c => c.Claim).Distinct(StringComparer.Ordinal).Count() != claims.Count)
        {
            return Result.Failure(ScopeClaim.Invalid());
        }

        Claims = claims;
        return Result.Success();
    }

    /// <summary>True for a name that needs no registration: the built-in scopes and the two kept for later (<c>phone</c>, <c>address</c>).</summary>
    public static bool NeedsNoRecord(string name) => name == Evaluate || ApiResource.ReservedScopes.Contains(name);

    public static Result<ScopeRecord> Create(Guid organizationId, string? name, string? displayName, string? description, bool consentRequired = false)
    {
        if (!ScopeNames.IsValid(name))
        {
            return Result.Failure<ScopeRecord>(Error.Validation("scope.name_invalid", "A scope name is letters, digits and . _ : - only, at most 64 characters, and starts with a letter or digit."));
        }

        if (NeedsNoRecord(name!))
        {
            return Result.Failure<ScopeRecord>(Error.Validation("scope.reserved", "This name belongs to the product and cannot be registered."));
        }

        return Text(displayName, description) is { } refused
            ? Result.Failure<ScopeRecord>(refused)
            : Result.Success(new ScopeRecord(Guid.CreateVersion7(), organizationId, name!, Blank(displayName), Blank(description), consentRequired, 1));
    }

    public static ScopeRecord Rehydrate(Guid id, Guid organizationId, string name, string? displayName, string? description, bool consentRequired, int rowVersion, IReadOnlyList<ScopeClaim>? claims = null, IReadOnlyList<string>? requiredPermissions = null) =>
        new(id, organizationId, name, displayName, description, consentRequired, rowVersion) { Claims = claims ?? NoClaims, RequiredPermissions = requiredPermissions ?? [] };

    /// <summary>A null field is left as it is; an empty text is cleared.</summary>
    public Result Change(string? displayName, string? description, bool? consentRequired = null)
    {
        if (Text(displayName, description) is { } refused)
        {
            return Result.Failure(refused);
        }

        DisplayName = displayName is null ? DisplayName : Blank(displayName);
        Description = description is null ? Description : Blank(description);
        ConsentRequired = consentRequired ?? ConsentRequired;
        return Result.Success();
    }

    /// <summary>After a write was stored against <paramref name="expected"/>.</summary>
    public void Saved(int expected) => RowVersion = expected + 1;

    private static Error? Text(string? displayName, string? description) =>
        displayName?.Trim().Length > MaxDisplayNameLength || description?.Trim().Length > MaxDescriptionLength
        || (displayName?.Any(char.IsControl) ?? false) || (description?.Any(c => char.IsControl(c) && c is not ('\r' or '\n')) ?? false)
            ? Error.Validation("scope.text_invalid", $"A display name has at most {MaxDisplayNameLength} characters and a description at most {MaxDescriptionLength}.")
            : null;

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
