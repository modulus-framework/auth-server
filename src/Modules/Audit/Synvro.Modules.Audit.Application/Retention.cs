using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Audit.Contracts;

namespace Synvro.Modules.Audit.Application;

/// <summary>An organization's own choice. A period that is null means kept forever; the hold is the organization's, apart from the platform's.</summary>
public sealed record RetentionSettings(int? AuditDays, int? SecurityEventDays, bool LegalHold, string? LegalHoldReason);

/// <summary>Version 0: nothing was ever set.</summary>
public sealed record StoredRetention(RetentionSettings Settings, int Version);

public interface IAuditRetentionStore
{
    Task<StoredRetention> GetAsync(Guid organization, CancellationToken cancellationToken);

    /// <returns>False when <paramref name="version"/> is no longer the stored one.</returns>
    Task<bool> SaveAsync(Guid organization, RetentionSettings settings, int version, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>Read the policy (permission <c>audit.retention.read</c>).</summary>
public sealed class AuditRetentionQueries(IAuditRetentionStore store, IPermissionAuthorizer authorizer, IUnitOfWork unitOfWork, IOrganizationContextAccessor context)
{
    public async Task<Result<RetentionPolicyDto>> GetAsync(CancellationToken cancellationToken)
    {
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (!await authorizer.IsAllowedAsync("audit.retention.read", cancellationToken))
        {
            return Result.Failure<RetentionPolicyDto>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var stored = await store.GetAsync(organization, cancellationToken);
            return Result.Success(RetentionPolicies.ToDto(stored.Settings, stored.Version));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }
}

internal static class RetentionPolicies
{
    public const string Audit = "audit";

    public const string SecurityEvents = "security_events";

    /// <summary>The platform floor (owner decision 2026-12-25). The database holds it too.</summary>
    public const int MinimumDays = 365;

    private const int MaximumDays = 36500;

    public static RetentionPolicyDto ToDto(RetentionSettings settings, int version)
    {
        var classes = new List<RetentionClassDto>();
        if (settings.AuditDays is { } audit)
        {
            classes.Add(new(Audit, audit));
        }

        if (settings.SecurityEventDays is { } security)
        {
            classes.Add(new(SecurityEvents, security));
        }

        return new(classes, settings.LegalHold, settings.LegalHoldReason, version);
    }

    public static Result<RetentionSettings> From(IReadOnlyList<RetentionClassDto>? classes, bool? legalHold, string? reason)
    {
        if (classes is null || legalHold is null || classes.Any(c => c is null || c.Class is not (Audit or SecurityEvents) || c.Days is < MinimumDays or > MaximumDays)
            || classes.DistinctBy(c => c.Class).Count() != classes.Count)
        {
            return Invalid($"'classes' lists '{Audit}' and '{SecurityEvents}' at most once each, with 'days' from {MinimumDays} to {MaximumDays}; a class left out is kept forever. 'legalHold' is required.");
        }

        var text = reason?.Trim();
        if (legalHold.Value && (string.IsNullOrEmpty(text) || text.Length > 500 || text.Any(char.IsControl)))
        {
            return Invalid("A legal hold needs a 'legalHoldReason' of at most 500 characters.");
        }

        return Result.Success(new RetentionSettings(
            classes.FirstOrDefault(c => c.Class == Audit)?.Days, classes.FirstOrDefault(c => c.Class == SecurityEvents)?.Days, legalHold.Value, legalHold.Value ? text : null));
    }

    private static Result<RetentionSettings> Invalid(string message) => Result.Failure<RetentionSettings>(Error.Validation("audit.retention_invalid", message));
}

/// <summary>
/// FR-AUD-004: replace the organization's retention policy and its own legal hold. Records past a period are deleted for good, so it needs step-up and the version read. The platform's hold
/// is not touched by it.
/// </summary>
public sealed record ReplaceRetentionPolicyCommand(IReadOnlyList<RetentionClassDto>? Classes, bool? LegalHold, string? LegalHoldReason, int? Version)
    : ICommand<RetentionPolicyDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<RetentionPolicyDto>
{
    string IPermissionGuarded.Permission => "audit.retention.update";

    string IAuditedCommand.AuditAction => "audit.retention.update";

    AuditDetails IAuditedCommand<RetentionPolicyDto>.Audit(RetentionPolicyDto response, OrganizationId? organization) => AuditDetails.OnOrganization(organization);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.OnOrganization(organization);
}

public sealed class ReplaceRetentionPolicyHandler(IAuditRetentionStore store, IOrganizationContextAccessor context, IClock clock)
    : ICommandHandler<ReplaceRetentionPolicyCommand, RetentionPolicyDto>
{
    public async Task<Result<RetentionPolicyDto>> HandleAsync(ReplaceRetentionPolicyCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        var settings = RetentionPolicies.From(command.Classes, command.LegalHold, command.LegalHoldReason);
        if (settings.IsFailure)
        {
            return Result.Failure<RetentionPolicyDto>(settings.Error);
        }

        return command.Version is { } version && await store.SaveAsync(organization, settings.Value, version, clock.UtcNow, cancellationToken)
            ? Result.Success(RetentionPolicies.ToDto(settings.Value, version + 1))
            : Result.Failure<RetentionPolicyDto>(Error.PreconditionFailed("concurrency.stale", "The policy changed since it was read. Read it again and send its ETag as If-Match."));
    }
}
