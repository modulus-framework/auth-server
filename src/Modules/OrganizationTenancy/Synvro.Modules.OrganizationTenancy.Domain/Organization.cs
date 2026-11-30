using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;

namespace Synvro.Modules.OrganizationTenancy.Domain;

/// <summary>
/// The organization aggregate: identity, hostname, lifecycle (state-machines.md) and the facts resolution needs. Every transition needs a reason; step-up and audit are
/// applied by the command pipeline (FR-RLM-003). Settings live in a separate document (FR-RLM-005).
/// </summary>
public sealed class Organization
{
    private Organization(OrganizationId id, string name, Slug slug, Hostname primaryHostname, DateTimeOffset now, Guid? createdBy)
    {
        Id = id;
        Name = name;
        Slug = slug;
        PrimaryHostname = primaryHostname;
        Issuer = new Uri($"https://{primaryHostname.Value}/");
        Status = OrganizationStatus.Provisioning;
        CreatedAt = UpdatedAt = now;
        CreatedBy = createdBy;
    }

    public OrganizationId Id { get; }

    public string Name { get; private set; }

    public Slug Slug { get; }

    public Hostname PrimaryHostname { get; }

    public Uri Issuer { get; }

    public OrganizationStatus Status { get; private set; }

    public string? StatusReason { get; private set; }

    public DateTimeOffset? PendingDeletionAt { get; private set; }

    public DateTimeOffset? DeleteAfter { get; private set; }

    /// <summary>Why the organization is under legal hold (FR-RLM-011); null when it is not. Shown to platform callers only.</summary>
    public string? LegalHoldReason { get; private set; }

    /// <summary>When its erasure started (FR-RLM-010). From then on it cannot be restored; it stays <c>PendingDeletion</c> until the erasure is complete.</summary>
    public DateTimeOffset? ErasureStartedAt { get; private set; }

    public int SettingsVersion { get; private set; } = 1;

    /// <summary>Optimistic-concurrency token, exposed as the ETag of the organization resource.</summary>
    public int RowVersion { get; private set; } = 1;

    public Guid? CreatedBy { get; }

    public DateTimeOffset CreatedAt { get; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Only an <c>Active</c> organization serves authentication, token, introspection and userinfo traffic (state-machines.md).</summary>
    public bool ServesTraffic => Status == OrganizationStatus.Active;

    public static Result<Organization> Create(OrganizationId id, string? name, string? slug, string? hostname, Func<string, bool> isReserved, DateTimeOffset now, Guid? createdBy)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 120)
        {
            return Result.Failure<Organization>(Error.Validation("organization.name_invalid", "The name must be 1-120 characters."));
        }

        var slugResult = Slug.Create(slug, isReserved);
        if (slugResult.IsFailure)
        {
            return Result.Failure<Organization>(slugResult.Error);
        }

        var host = Hostname.Create(hostname);
        return host.IsFailure
            ? Result.Failure<Organization>(host.Error)
            : Result.Success(new Organization(id, name.Trim(), slugResult.Value, host.Value, now, createdBy));
    }

    /// <summary>Rebuilds an organization from storage. Values were validated when the organization was created, so nothing is re-checked here.</summary>
    public static Organization Rehydrate(
        OrganizationId id,
        string name,
        string slug,
        string primaryHostname,
        OrganizationStatus status,
        string? statusReason,
        DateTimeOffset? pendingDeletionAt,
        DateTimeOffset? deleteAfter,
        int settingsVersion,
        Guid? createdBy,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt,
        int rowVersion = 1,
        string? legalHoldReason = null,
        DateTimeOffset? erasureStartedAt = null) =>
        new(id, name, Slug.FromStored(slug), Hostname.FromStored(primaryHostname), createdAt, createdBy)
        {
            Status = status,
            StatusReason = statusReason,
            PendingDeletionAt = pendingDeletionAt,
            DeleteAfter = deleteAfter,
            SettingsVersion = settingsVersion,
            UpdatedAt = updatedAt,
            RowVersion = rowVersion,
            LegalHoldReason = legalHoldReason,
            ErasureStartedAt = erasureStartedAt,
        };

    /// <summary>The saga's last step: <c>Provisioning → Active</c>, once all provisioning steps are done (FR-RLM-002).</summary>
    public Result CompleteProvisioning(DateTimeOffset now) =>
        Transition(OrganizationStatus.Provisioning, OrganizationStatus.Active, null, now, reasonRequired: false);

    /// <summary>Changes the display name (the slug and hostname never change).</summary>
    public Result Rename(string? name, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 120)
        {
            return Result.Failure(Error.Validation("organization.name_invalid", "The name must be 1-120 characters."));
        }

        Name = name.Trim();
        UpdatedAt = now;
        return Result.Success();
    }

    public Result Suspend(string? reason, DateTimeOffset now) => Transition(OrganizationStatus.Active, OrganizationStatus.Suspended, reason, now);

    /// <summary>Re-activation from <c>Suspended</c>, or from <c>Archived</c> (reversible by a platform admin).</summary>
    public Result Activate(string? reason, DateTimeOffset now) =>
        Status is OrganizationStatus.Suspended or OrganizationStatus.Archived
            ? Transition(Status, OrganizationStatus.Active, reason, now)
            : Invalid(OrganizationStatus.Active);

    public Result Archive(string? reason, DateTimeOffset now) => Transition(OrganizationStatus.Suspended, OrganizationStatus.Archived, reason, now);

    public Result RequestDeletion(string? reason, DateTimeOffset now, int graceDays)
    {
        var result = Transition(OrganizationStatus.Archived, OrganizationStatus.PendingDeletion, reason, now);
        if (result.IsSuccess)
        {
            PendingDeletionAt = now;
            DeleteAfter = now.AddDays(graceDays);
        }

        return result;
    }

    /// <summary><c>PendingDeletion → Archived</c> within the grace period.</summary>
    public Result Restore(string? reason, DateTimeOffset now)
    {
        if (ErasureStartedAt is not null)
        {
            return ErasureHasStarted();
        }

        var result = Transition(OrganizationStatus.PendingDeletion, OrganizationStatus.Archived, reason, now);
        if (result.IsSuccess)
        {
            PendingDeletionAt = null;
            DeleteAfter = null;
        }

        return result;
    }

    /// <summary>The completion of an erasure (FR-RLM-010): only once it has started, and so only after the grace period (AS-RLM-07). <c>Deleted</c> is terminal.</summary>
    public Result MarkDeleted(DateTimeOffset now)
    {
        if (Status != OrganizationStatus.PendingDeletion)
        {
            return Invalid(OrganizationStatus.Deleted);
        }

        if (DeleteAfter is { } after && now < after)
        {
            return Result.Failure(Error.Conflict("organization.grace_period_active", "The grace period has not elapsed."));
        }

        if (LegalHoldReason is not null)
        {
            return UnderLegalHold();
        }

        if (ErasureStartedAt is null)
        {
            return Result.Failure(Error.Conflict("organization.erasure_not_started", "The erasure of the organization has not started."));
        }

        return Transition(OrganizationStatus.PendingDeletion, OrganizationStatus.Deleted, "grace period elapsed", now, reasonRequired: false);
    }

    /// <summary>
    /// FR-RLM-010: the point of no return. Allowed after the grace period and without a legal hold. No host command calls it: the start that is stored is made by the database
    /// (<c>organizations.start_erasure</c>, FR-RLM-013), which adds the wait after a release. This states what a started organization is, for the rules that follow from it.
    /// </summary>
    public Result StartErasure(DateTimeOffset now)
    {
        if (Status != OrganizationStatus.PendingDeletion)
        {
            return Invalid(OrganizationStatus.Deleted);
        }

        if (ErasureStartedAt is not null)
        {
            return ErasureHasStarted();
        }

        if (DeleteAfter is not { } after || now < after)
        {
            return Result.Failure(Error.Conflict("organization.grace_period_active", "The grace period has not elapsed."));
        }

        if (LegalHoldReason is not null)
        {
            return UnderLegalHold();
        }

        ErasureStartedAt = UpdatedAt = now;
        return Result.Success();
    }

    /// <summary>FR-RLM-011: allowed in any state until erasure has started. It changes no state.</summary>
    public Result SetLegalHold(string? reason, DateTimeOffset now)
    {
        if (ErasureStartedAt is not null || Status == OrganizationStatus.Deleted)
        {
            return ErasureHasStarted();
        }

        if (LegalHoldReason is not null)
        {
            return Result.Failure(Error.Conflict("organization.legal_hold_set", "The organization is already under legal hold."));
        }

        if (!IsHoldReason(reason))
        {
            return HoldReasonRequired();
        }

        LegalHoldReason = reason!.Trim();
        UpdatedAt = now;
        return Result.Success();
    }

    /// <summary>The reason of a release is required too; the audit record carries who released it, and the hold's reason is removed.</summary>
    public Result ReleaseLegalHold(string? reason, DateTimeOffset now)
    {
        if (LegalHoldReason is null)
        {
            return Result.Failure(Error.Conflict("organization.legal_hold_not_set", "The organization is not under legal hold."));
        }

        if (!IsHoldReason(reason))
        {
            return HoldReasonRequired();
        }

        LegalHoldReason = null;
        UpdatedAt = now;
        return Result.Success();
    }

    private const int MaxHoldReason = 500;

    private static bool IsHoldReason(string? reason) => !string.IsNullOrWhiteSpace(reason) && reason.Trim().Length <= MaxHoldReason;

    private static Result HoldReasonRequired() =>
        Result.Failure(Error.Validation("organization.reason_required", "A reason of at most 500 characters is required."));

    private static Result UnderLegalHold() => Result.Failure(Error.Conflict("organization.legal_hold", "The organization is under legal hold."));

    private static Result ErasureHasStarted() =>
        Result.Failure(Error.Conflict("organization.erasure_started", "The erasure of the organization has started and cannot be undone."));

    private Result Transition(OrganizationStatus from, OrganizationStatus to, string? reason, DateTimeOffset now, bool reasonRequired = true)
    {
        if (Status != from)
        {
            return Invalid(to);
        }

        if (reasonRequired && string.IsNullOrWhiteSpace(reason))
        {
            return Result.Failure(Error.Validation("organization.reason_required", "A reason is required for this transition."));
        }

        Status = to;
        StatusReason = reason?.Trim();
        UpdatedAt = now;
        return Result.Success();
    }

    private Result Invalid(OrganizationStatus to) =>
        Result.Failure(Error.Conflict("organization.invalid_transition", $"An organization in {Status} cannot move to {to}."));
}
