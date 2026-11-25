using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.OrganizationTenancy.Domain;

/// <summary>
/// The address of an organization's future owner (FR-RLM-001). The checks are the same as module 004's address rules, so an address accepted here can be invited there. The address is personal
/// data: it is never put in an event, a log or a response.
/// </summary>
public static class OwnerEmail
{
    public const int MaxLength = 254;

    public static Result<string> Parse(string? input)
    {
        var trimmed = input?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return Result.Failure<string>(Error.Validation("organization.owner_email_required", "The owner's email address is required."));
        }

        var at = trimmed.IndexOf('@', StringComparison.Ordinal);
        return trimmed.Length > MaxLength || at <= 0 || at != trimmed.LastIndexOf('@') || at == trimmed.Length - 1 || trimmed.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            ? Result.Failure<string>(Error.Validation("organization.owner_email_invalid", "A valid email address is required for the owner."))
            : Result.Success(trimmed);
    }
}
