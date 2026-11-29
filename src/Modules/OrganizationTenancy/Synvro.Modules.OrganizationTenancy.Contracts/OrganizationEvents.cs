namespace Synvro.Modules.OrganizationTenancy.Contracts;

/// <summary>Event type names and payloads published by module 001. Payloads carry ids and non-sensitive fields only (Constitution IV).</summary>
public static class OrganizationEventTypes
{
    public const string Created = "organization.created";
    public const string ProvisioningRequested = "organization.provisioning_requested";
    /// <summary>Published by modules 006 (<c>keys</c>) and 013 (<c>rbac-defaults</c>), declared here, consumed by the provisioning saga.</summary>
    public const string ProvisioningStepCompleted = "organization.provisioning_step_completed";
    /// <summary>Compensation signal: provisioning gave up; the modules that completed steps (keys, roles, ...) remove what they created.</summary>
    public const string ProvisioningFailed = "organization.provisioning_failed";
    public const string StatusChanged = "organization.status_changed";
    public const string SettingsChanged = "organization.settings_changed";
    public const string Deleted = "organization.deleted";
    /// <summary>The owner invitation was resent or its address replaced (FR-RLM-001). Carries the organization id only, never the address.</summary>
    public const string OwnerInvitationRequested = "organization.owner_invitation_requested";
    /// <summary>A recovery of ownership was requested (FR-RLM-009); module 004 tells the owners.</summary>
    public const string OwnerRecoveryRequested = "organization.owner_recovery_requested";
    /// <summary>The waiting period of a recovery has passed (FR-RLM-009); module 004 sends the invitation and tells the owners.</summary>
    public const string OwnerRecoveryInvited = "organization.owner_recovery_invited";
}

public sealed record OrganizationOwnerInvitationRequested(Guid OrganizationId);

/// <summary>Ids only: who owned the organization when the recovery was requested, and which recovery it is. Never the address.</summary>
public sealed record OrganizationOwnerRecoveryRequested(Guid OrganizationId, Guid RecoveryId, IReadOnlyList<Guid> OwnerUserIds);

/// <summary>Ids only. <c>OwnerUserIds</c> are those who owned the organization when the recovery was requested.</summary>
public sealed record OrganizationOwnerRecoveryInvited(Guid OrganizationId, Guid RecoveryId, IReadOnlyList<Guid> OwnerUserIds);

public sealed record OrganizationCreated(Guid OrganizationId, string Slug, string PrimaryHostname, string Issuer);

public sealed record OrganizationProvisioningRequested(Guid OrganizationId);

public sealed record OrganizationProvisioningStepCompleted(Guid OrganizationId, string Step);

public sealed record OrganizationProvisioningFailed(Guid OrganizationId, string FailedStep, IReadOnlyList<string> StepsToCompensate);

public sealed record OrganizationStatusChanged(Guid OrganizationId, string From, string To, string? Reason);

/// <summary>Carries the names of the changed settings, never their values.</summary>
public sealed record OrganizationSettingsChanged(Guid OrganizationId, int SettingsVersion, IReadOnlyList<string> ChangedFields);

/// <summary>Tombstone: after the hard delete only ids and the slug remain (A-11).</summary>
public sealed record OrganizationDeleted(Guid OrganizationId, string Slug, DateTimeOffset SlugReservedUntil);
