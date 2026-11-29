using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.OrganizationTenancy.Domain;

/// <summary>The states of <c>state-machines.md</c>.</summary>
public enum OwnerRecoveryStatus
{
    AwaitingApproval,
    Waiting,
    Invited,
    Accepted,
    Cancelled,
    Expired,
}

/// <summary>What must be true of an organization before its ownership can be recovered. <c>HasAcceptedOwner</c> false means the creation-time invitation is still the way (FR-RLM-001).</summary>
public sealed record OwnerRecoveryEligibility(OrganizationStatus Status, bool IsPlatformOrganization, bool HasAcceptedOwner);

/// <summary>
/// One recovery of an organization whose owner lost access (FR-RLM-009): who may approve it and when each step may happen. Step-up, permissions, audit and "one open recovery per organization"
/// are checked by the commands and the store. The address is personal data: it is erased in every final state and is never put in an event or a log.
/// </summary>
public sealed class OwnerRecovery
{
    public static readonly TimeSpan ApprovalWindow = TimeSpan.FromDays(7);

    /// <summary>Counted from the second approval. Deliberately not configurable: it gives the current owners time to cancel.</summary>
    public static readonly TimeSpan WaitingPeriod = TimeSpan.FromHours(72);

    private OwnerRecovery(Guid requestedBy, string? email, string reason, string ticketReference, DateTimeOffset now) =>
        (RequestedBy, Email, Reason, TicketReference, RequestedAt) = (requestedBy, email, reason, ticketReference, now);

    public OwnerRecoveryStatus Status { get; private set; } = OwnerRecoveryStatus.AwaitingApproval;

    /// <summary>Fixed at the request: each approval is for exactly this address. Null in a final state.</summary>
    public string? Email { get; private set; }

    public string Reason { get; }

    public string TicketReference { get; }

    public Guid RequestedBy { get; }

    public DateTimeOffset RequestedAt { get; }

    public Guid? FirstApprover { get; private set; }

    public bool FirstApproverIsOwner { get; private set; }

    public Guid? SecondApprover { get; private set; }

    public DateTimeOffset? ApprovedAt { get; private set; }

    public DateTimeOffset? InvitationExpiresAt { get; private set; }

    public bool IsOpen => Status is OwnerRecoveryStatus.AwaitingApproval or OwnerRecoveryStatus.Waiting or OwnerRecoveryStatus.Invited;

    public static Result<OwnerRecovery> Request(OwnerRecoveryEligibility eligibility, Guid requestedBy, string? email, string? reason, string? ticketReference, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(eligibility);
        if (eligibility.IsPlatformOrganization)
        {
            return Refused(Error.Conflict("organization.platform_protected", "The Platform Organization's ownership cannot be recovered this way."));
        }

        if (eligibility.Status != OrganizationStatus.Active)
        {
            return Refused(Error.Conflict("organization.invalid_state", $"Ownership cannot be recovered while the organization is {eligibility.Status}."));
        }

        if (!eligibility.HasAcceptedOwner)
        {
            return Refused(Error.Conflict("organization.owner_recovery_no_accepted_owner", "No owner has accepted yet: resend or replace the owner invitation instead."));
        }

        var address = OwnerEmail.Parse(email);
        if (address.IsFailure)
        {
            return Refused(address.Error);
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            return Refused(Error.Validation("organization.owner_recovery_reason_required", "A reason is required."));
        }

        return string.IsNullOrWhiteSpace(ticketReference)
            ? Refused(Error.Validation("organization.owner_recovery_ticket_required", "A ticket reference is required."))
            : Result.Success(new OwnerRecovery(requestedBy, address.Value, reason.Trim(), ticketReference.Trim(), now));

        static Result<OwnerRecovery> Refused(Error error) => Result.Failure<OwnerRecovery>(error);
    }

    /// <summary>A recovery read back from storage. No rule is checked here: it was checked when the state was reached.</summary>
    public static OwnerRecovery Rehydrate(
        OwnerRecoveryStatus status, string? email, string reason, string ticketReference, Guid requestedBy, Guid? firstApprover, bool firstApproverIsOwner, Guid? secondApprover,
        DateTimeOffset requestedAt, DateTimeOffset? approvedAt, DateTimeOffset? invitationExpiresAt) =>
        new(requestedBy, email, reason, ticketReference, requestedAt)
        {
            Status = status,
            FirstApprover = firstApprover,
            FirstApproverIsOwner = firstApproverIsOwner,
            SecondApprover = secondApprover,
            ApprovedAt = approvedAt,
            InvitationExpiresAt = invitationExpiresAt,
        };

    public Result Approve(Guid approver, bool isPlatformOwner, DateTimeOffset now)
    {
        if (!IsOpen)
        {
            return Closed();
        }

        if (Status != OwnerRecoveryStatus.AwaitingApproval)
        {
            return Result.Failure(Error.Conflict("organization.owner_recovery_not_awaiting_approval", "This recovery is already approved."));
        }

        if (now >= RequestedAt + ApprovalWindow)
        {
            return Expired();
        }

        if (approver == RequestedBy)
        {
            return Result.Failure(Error.Forbidden("organization.owner_recovery_self_approval", "The requester cannot approve their own request."));
        }

        if (approver == FirstApprover)
        {
            return Result.Failure(Error.Conflict("organization.owner_recovery_already_approved", "You have already approved this request."));
        }

        if (FirstApprover is null)
        {
            (FirstApprover, FirstApproverIsOwner) = (approver, isPlatformOwner);
            return Result.Success();
        }

        // Refused rather than recorded, so that the second place stays free for a platform owner.
        if (!FirstApproverIsOwner && !isPlatformOwner)
        {
            return Result.Failure(Error.Forbidden("organization.owner_recovery_needs_platform_owner", "One of the two approvers must be a platform owner."));
        }

        (SecondApprover, ApprovedAt, Status) = (approver, now, OwnerRecoveryStatus.Waiting);
        return Result.Success();
    }

    public Result MarkInvited(DateTimeOffset now, DateTimeOffset invitationExpiresAt)
    {
        if (Status != OwnerRecoveryStatus.Waiting)
        {
            return IsOpen ? Result.Failure(Error.Conflict("organization.owner_recovery_not_waiting", "Only an approved, waiting recovery can be invited.")) : Closed();
        }

        if (now < ApprovedAt + WaitingPeriod)
        {
            return Result.Failure(Error.Conflict("organization.owner_recovery_waiting", "The waiting period has not passed."));
        }

        (InvitationExpiresAt, Status) = (invitationExpiresAt, OwnerRecoveryStatus.Invited);
        return Result.Success();
    }

    public Result Accept(DateTimeOffset now)
    {
        if (Status != OwnerRecoveryStatus.Invited)
        {
            return IsOpen ? Result.Failure(Error.Conflict("organization.owner_recovery_not_invited", "No invitation has been sent.")) : Closed();
        }

        if (now >= InvitationExpiresAt)
        {
            return Expired();
        }

        Close(OwnerRecoveryStatus.Accepted);
        return Result.Success();
    }

    /// <summary>By a current owner, or because the organization left <c>Active</c>.</summary>
    public Result Cancel()
    {
        if (!IsOpen)
        {
            return Closed();
        }

        Close(OwnerRecoveryStatus.Cancelled);
        return Result.Success();
    }

    /// <summary>True when this call expired it. A waiting recovery never expires: both approvals were given in time.</summary>
    public bool ExpireIfDue(DateTimeOffset now)
    {
        var due = (Status == OwnerRecoveryStatus.AwaitingApproval && now >= RequestedAt + ApprovalWindow)
            || (Status == OwnerRecoveryStatus.Invited && now >= InvitationExpiresAt);
        if (due)
        {
            Close(OwnerRecoveryStatus.Expired);
        }

        return due;
    }

    private void Close(OwnerRecoveryStatus final) => (Status, Email) = (final, null);

    private static Result Closed() => Result.Failure(Error.Conflict("organization.owner_recovery_closed", "This recovery is closed."));

    private static Result Expired() => Result.Failure(Error.Conflict("organization.owner_recovery_expired", "This recovery has expired."));
}
