using System.Text.Json;
using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.Applications.Domain;

/// <summary>
/// A claim a granted scope adds to tokens (FR-APP-005, <c>docs/requirements/proposal-scopes.md</c> point 5): the value of a user attribute (<see cref="Attribute"/>), or a fixed value
/// (<see cref="ValueJson"/>). A mapping can never take the name of a claim that carries identity, lifetime, organization, roles or permissions, or that the protocol itself reads.
/// </summary>
public sealed record ScopeClaim(string Claim, string? Attribute, string? ValueJson)
{
    public const int MaxPerScope = 10;
    public const int MaxPerOrganization = 30;
    public const int MaxNameLength = 64;
    public const int MaxTextLength = 1024;

    public const string AttributeKind = "attribute";
    public const string ConstantKind = "constant";

    // Claims the product issues, the members of an introspection answer, and claims other standards give authority to.
    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
    {
        "sub", "iss", "aud", "exp", "nbf", "iat", "jti", "typ", "azp", "nonce", "sid", "at_hash", "c_hash", "s_hash", "auth_time", "amr", "acr", "mfa", "cnf", "act", "may_act", "events",
        "client_id", "scope", "scp", "active", "token_type", "token_use", "username", "name", "preferred_username", "locale", "zoneinfo", "email", "email_verified",
        "role", "roles", "group", "groups", "permission", "permissions", "claims_omitted", "org", "org_id", "organization", "organization_id", "unit", "units",
    };

    public string Kind => Attribute is null ? ConstantKind : AttributeKind;

    public static bool IsReserved(string claim) =>
        Reserved.Contains(claim) || claim.StartsWith("synvro", StringComparison.Ordinal) || claim.StartsWith("oi_", StringComparison.Ordinal);

    public static Error Invalid() => Error.Validation(
        "scope.claim_invalid",
        $"A claim name is lower-case letters, digits and '_', at most {MaxNameLength}, and appears once. An 'attribute' mapping names a user attribute; a 'constant' one has a text (1 to {MaxTextLength} characters), a number or a boolean.");

    public static Error OverLimit() => Error.Validation("scope.claim_limit", $"A scope has at most {MaxPerScope} claim mappings and an organization at most {MaxPerOrganization}.");

    public static Result<ScopeClaim> Create(string? claim, string? kind, string? attribute, JsonElement? value)
    {
        if (claim is not { Length: > 0 and <= MaxNameLength } || !claim.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_'))
        {
            return Result.Failure<ScopeClaim>(Invalid());
        }

        if (IsReserved(claim))
        {
            return Result.Failure<ScopeClaim>(Error.Validation("scope.claim_reserved", $"The claim '{claim}' belongs to the product and cannot be mapped."));
        }

        var given = value is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) };
        return kind switch
        {
            AttributeKind when !given && IsAttributeKey(attribute) => Result.Success(new ScopeClaim(claim, attribute, null)),
            ConstantKind when attribute is null && given && IsConstant(value!.Value) => Result.Success(new ScopeClaim(claim, null, value.Value.GetRawText())),
            _ => Result.Failure<ScopeClaim>(Invalid()),
        };
    }

    // The key rule of user attributes (module 004).
    private static bool IsAttributeKey(string? key) =>
        key is { Length: > 0 and <= MaxNameLength } && key[0] is >= 'a' and <= 'z' && key.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '.' or '-');

    private static bool IsConstant(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True or JsonValueKind.False => true,
        JsonValueKind.Number => value.TryGetInt64(out _) || (value.TryGetDouble(out var number) && double.IsFinite(number)),
        JsonValueKind.String => IsText(value),
        _ => false,
    };

    // A text the database and a token can hold: no NUL and no half of a surrogate pair.
    private static bool IsText(JsonElement value)
    {
        try
        {
            return value.GetString() is { Length: > 0 and <= MaxTextLength } text && !text.Contains('\0', StringComparison.Ordinal);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
