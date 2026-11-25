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
}

public sealed record OrganizationOwnerInvitationRequested(Guid OrganizationId);

public sealed record OrganizationCreated(Guid OrganizationId, string Slug, string PrimaryHostname, string Issuer);

public sealed record OrganizationProvisioningRequested(Guid OrganizationId);

public sealed record OrganizationProvisioningStepCompleted(Guid OrganizationId, string Step);

public sealed record OrganizationProvisioningFailed(Guid OrganizationId, string FailedStep, IReadOnlyList<string> StepsToCompensate);

public sealed record OrganizationStatusChanged(Guid OrganizationId, string From, string To, string? Reason);

/// <summary>Carries the names of the changed settings, never their values.</summary>
public sealed record OrganizationSettingsChanged(Guid OrganizationId, int SettingsVersion, IReadOnlyList<string> ChangedFields);

/// <summary>Tombstone: after the hard delete only ids and the slug remain (A-11).</summary>
public sealed record OrganizationDeleted(Guid OrganizationId, string Slug, DateTimeOffset SlugReservedUntil);
