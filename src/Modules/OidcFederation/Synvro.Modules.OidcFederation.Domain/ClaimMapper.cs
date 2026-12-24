using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.OidcFederation.Domain;

public sealed record ClaimMapperInput(string? SourceClaim, string? TargetAttribute, string? Mode);

/// <summary>
/// Copies one claim of a provider into one custom attribute of the person (FR-FED-006). <c>import</c> writes it when the account is made; <c>sync-on-login</c> at every sign-in too.
/// Only custom attributes are targets: who the person is, their state and what they may do never come from a provider.
/// </summary>
public sealed record ClaimMapper(string SourceClaim, string TargetAttribute, string Mode)
{
    public const string Import = "import";
    public const string SyncOnLogin = "sync-on-login";
    public const int Max = 20;

    // Names that read as the account itself or as authority, so that no later use of an attribute can mistake a provider's word for ours.
    private static readonly HashSet<string> Protected = new(StringComparer.Ordinal)
    {
        "id", "sub", "username", "email", "email_verified", "status", "password", "role", "roles", "group", "groups", "permissions", "organization", "organization_id", "unit", "units", "amr", "mfa",
    };

    public static Result<IReadOnlyList<ClaimMapper>> Validate(IReadOnlyList<ClaimMapperInput>? inputs)
    {
        static Result<IReadOnlyList<ClaimMapper>> Refuse(string why) => Result.Failure<IReadOnlyList<ClaimMapper>>(Error.Validation("idp.mapper_invalid", why));

        if (inputs is null || inputs.Count > Max)
        {
            return Refuse($"A list of at most {Max} mappers is required.");
        }

        List<ClaimMapper> mappers = [];
        foreach (var input in inputs)
        {
            var mode = input?.Mode ?? Import;
            if (input?.SourceClaim is not { Length: > 0 and <= 128 } claim || claim.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            {
                return Refuse("A claim name is 1 to 128 characters without spaces.");
            }

            if (input.TargetAttribute is not { Length: > 0 and <= 64 } target || target[0] is not (>= 'a' and <= 'z')
                || !target.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '.' or '-') || Protected.Contains(target))
            {
                return Refuse("The target is a custom attribute: lower-case letters, digits, '_', '.' or '-', and not a name of the account itself or of its access.");
            }

            if (mode is not (Import or SyncOnLogin) || mappers.Any(m => m.TargetAttribute == target))
            {
                return Refuse("The mode is import or sync-on-login, and an attribute has one mapper.");
            }

            mappers.Add(new ClaimMapper(claim, target, mode));
        }

        return Result.Success<IReadOnlyList<ClaimMapper>>(mappers);
    }
}
