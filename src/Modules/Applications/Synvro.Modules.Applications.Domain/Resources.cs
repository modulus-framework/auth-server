using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.Applications.Domain;

/// <summary>
/// A resource (an API of the organization) whose identifier is the access token's <c>aud</c> (FR-APP-005, FR-OID-004; owner decision 2026-12-08,
/// <c>docs/requirements/proposal-resource-audiences.md</c>). It owns scopes: a token granted one of them is meant for this resource. <see cref="IntrospectionClientId"/> names the confidential
/// client that may introspect such tokens for it (FR-OID-010).
/// </summary>
public sealed class ApiResource
{
    public const int MaxIdentifierLength = 200;
    public const int MaxNameLength = 100;
    public const int MaxScopes = 50;

    /// <summary>Scopes with a meaning of their own (OpenID Connect, refresh, the admin and account APIs): never a resource's.</summary>
    public static readonly IReadOnlySet<string> ReservedScopes = new HashSet<string>(StringComparer.Ordinal)
    {
        "openid", "profile", "email", "phone", "address", "offline_access", "roles", "permissions", "groups", AdminAccess.Scope, AccountAccess.Scope,
    };

    private ApiResource(Guid id, Guid organizationId, string identifier, string name, IReadOnlyList<string> scopes, string? introspectionClientId, int rowVersion)
    {
        Id = id;
        OrganizationId = organizationId;
        Identifier = identifier;
        Name = name;
        Scopes = scopes;
        IntrospectionClientId = introspectionClientId;
        RowVersion = rowVersion;
    }

    public Guid Id { get; }

    public Guid OrganizationId { get; }

    /// <summary>Stored and compared exactly as written: it is what tokens carry.</summary>
    public string Identifier { get; }

    public string Name { get; private set; }

    public IReadOnlyList<string> Scopes { get; private set; }

    public string? IntrospectionClientId { get; private set; }

    public int RowVersion { get; private set; }

    public static Result<ApiResource> Create(Guid organizationId, string? identifier, string? name, IReadOnlyList<string>? scopes, bool? sensitive, string? introspectionClientId)
    {
        if (!IsValidIdentifier(identifier))
        {
            return Result.Failure<ApiResource>(Error.Validation("resource.identifier_invalid", $"The identifier must be an absolute https or urn URI without query or fragment, at most {MaxIdentifierLength} characters."));
        }

        var checkedFields = Check(name, scopes, sensitive, introspectionClientId);
        return checkedFields.IsFailure
            ? Result.Failure<ApiResource>(checkedFields.Error)
            : Result.Success(new ApiResource(Guid.CreateVersion7(), organizationId, identifier!, name!.Trim(), checkedFields.Value, Blank(introspectionClientId), 1));
    }

    public static ApiResource Rehydrate(Guid id, Guid organizationId, string identifier, string name, IReadOnlyList<string> scopes, string? introspectionClientId, int rowVersion) =>
        new(id, organizationId, identifier, name, scopes, introspectionClientId, rowVersion);

    /// <summary>A whole new write of the resource: an absent scope list is empty, an absent link is none. The identifier must be the one it has.</summary>
    public Result Replace(string? identifier, string? name, IReadOnlyList<string>? scopes, bool? sensitive, string? introspectionClientId)
    {
        if (!string.Equals(identifier, Identifier, StringComparison.Ordinal))
        {
            return Result.Failure(Error.Validation("resource.identifier_immutable", "The identifier of a resource cannot be changed; create another resource."));
        }

        var checkedFields = Check(name, scopes, sensitive, introspectionClientId);
        if (checkedFields.IsFailure)
        {
            return Result.Failure(checkedFields.Error);
        }

        Name = name!.Trim();
        Scopes = checkedFields.Value;
        IntrospectionClientId = Blank(introspectionClientId);
        return Result.Success();
    }

    /// <summary>After a write was stored against <paramref name="expected"/>.</summary>
    public void Saved(int expected) => RowVersion = expected + 1;

    public static bool IsValidIdentifier(string? identifier)
    {
        if (string.IsNullOrEmpty(identifier) || identifier.Length > MaxIdentifierLength || identifier.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            || identifier.Contains('?', StringComparison.Ordinal) || identifier.Contains('#', StringComparison.Ordinal))
        {
            return false;
        }

        if (identifier.StartsWith("urn:", StringComparison.OrdinalIgnoreCase))
        {
            // urn:<namespace>:<name>, both parts present (RFC 8141 in its simplest form).
            var parts = identifier.Split(':', 3);
            return parts.Length == 3 && parts[1].Length is > 0 and <= 32 && parts[1].All(c => char.IsAsciiLetterOrDigit(c) || c == '-') && parts[2].Length > 0;
        }

        return Uri.TryCreate(identifier, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps
            && identifier.StartsWith("https://", StringComparison.Ordinal)
            && !string.IsNullOrEmpty(uri.Host)
            && string.IsNullOrEmpty(uri.UserInfo);
    }

    private static Result<IReadOnlyList<string>> Check(string? name, IReadOnlyList<string>? scopes, bool? sensitive, string? introspectionClientId)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > MaxNameLength)
        {
            return Result.Failure<IReadOnlyList<string>>(Error.Validation("resource.name_invalid", $"A name of 1 to {MaxNameLength} characters is required."));
        }

        if (sensitive == true)
        {
            return Result.Failure<IReadOnlyList<string>>(Error.Validation("resource.sensitive_unsupported", "Sensitive resources need reference tokens, which are not available yet."));
        }

        IReadOnlyList<string> distinct = [.. (scopes ?? []).Distinct(StringComparer.Ordinal)];
        if (distinct.Count > MaxScopes || distinct.Any(s => !ScopeNames.IsValid(s)))
        {
            return Result.Failure<IReadOnlyList<string>>(Error.Validation("resource.scope_invalid", $"At most {MaxScopes} scopes; names are letters, digits and . _ : - only; wildcards are not allowed."));
        }

        if (distinct.Any(ReservedScopes.Contains))
        {
            return Result.Failure<IReadOnlyList<string>>(Error.Validation("resource.scope_reserved", "openid, profile, email, phone, address, offline_access, admin and account cannot belong to a resource."));
        }

        if (introspectionClientId is not null && (introspectionClientId.Length is 0 or > 128))
        {
            return Result.Failure<IReadOnlyList<string>>(InvalidClient());
        }

        return Result.Success(distinct);
    }

    public static Error InvalidClient() =>
        Error.Validation("resource.introspection_client_invalid", "The introspection client must be a confidential application of this organization.");

    private static string? Blank(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
