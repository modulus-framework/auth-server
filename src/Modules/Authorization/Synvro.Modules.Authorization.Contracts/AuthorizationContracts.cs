using System.Data.Common;

namespace Synvro.Modules.Authorization.Contracts;

/// <summary>Integration event types published by module 013 (<c>contracts/contracts.md</c>).</summary>
public static class AuthorizationEventTypes
{
    public const string RoleCreated = "role.created";
    public const string RoleUpdated = "role.updated";
    public const string RoleDeleted = "role.deleted";
    public const string RoleAssigned = "role.assigned";
    public const string RoleUnassigned = "role.unassigned";
}

/// <summary>Event data carries ids only (Constitution IV).</summary>
public sealed record RoleCreated(string RoleId, string? ParentId);

public sealed record RoleUpdated(string RoleId, IReadOnlyList<string> Fields);

public sealed record RoleDeleted(string RoleId);

public sealed record RoleAssigned(Guid SubjectId, string RoleRef);

public sealed record RoleUnassigned(Guid SubjectId, string RoleRef);

public sealed record RoleDto(string Id, string Name, string? ParentId, IReadOnlyList<string> Permissions, bool BuiltIn = false, [property: System.Text.Json.Serialization.JsonIgnore] int RowVersion = 0);

/// <summary>One page of roles: the built-in roles first, then the custom ones by id. <c>NextCursor</c> is opaque.</summary>
public sealed record RolePage(IReadOnlyList<RoleDto> Items, string? NextCursor);

public sealed record RoleAssignmentDto(Guid SubjectId, string RoleRef);

/// <summary>The role a command changed or removed (the caller re-reads it).</summary>
public sealed record RoleRefDto(string RoleId);

/// <summary>What the caller may do in one organization: the role ids it holds and the permissions they add up to.</summary>
public sealed record OrganizationCapabilities(Guid OrganizationId, IReadOnlyList<string> Roles, IReadOnlyList<string> Permissions);

/// <summary><c>getMyCapabilities</c> (drives console routes). <c>Platform</c> is filled only for a platform administrator acting on the Platform Organization; <c>Organizations</c> holds the organization of the request.</summary>
public sealed record CapabilitiesDto(IReadOnlyList<string> Platform, IReadOnlyList<OrganizationCapabilities> Organizations);

/// <summary>
/// FR-RLM-001: makes the person who accepted the owner invitation the first human <c>organization-owner</c>, inside the caller's transaction (application role, <c>app.organization_id</c> set).
/// For the invitation redemption only. False, with nothing written, when another user already holds the role: the caller must then roll back.
/// </summary>
public interface IInvitedOwnerRolePort
{
    Task<bool> TryGrantAsync(DbTransaction transaction, Guid organizationId, Guid userId, string correlationId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// FR-RLM-009: grants <c>organization-owner</c> to whoever accepted an owner recovery, with its audit record, in the caller's transaction. Other owners are left as they are.
    /// The caller has already accepted the recovery in this transaction.
    /// </summary>
    Task GrantRecoveredAsync(DbTransaction transaction, Guid organizationId, Guid userId, string correlationId, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>
/// FR-AUD-005: who is told of an organization's security events: the users holding <c>security-admin</c>, or its owners when nobody does. Direct assignments only, not through a group.
/// Committed data, on its own connection.
/// </summary>
public interface ISecurityAdminDirectory
{
    Task<IReadOnlyList<Guid>> UsersToAlertAsync(Guid organizationId, CancellationToken cancellationToken);
}

/// <summary>The users (not machine clients) who hold <c>organization-owner</c> of an organization, whatever their status. Committed data, on its own connection.</summary>
public interface IOrganizationOwnerDirectory
{
    Task<IReadOnlyList<Guid>> UserOwnersAsync(Guid organizationId, CancellationToken cancellationToken);
}

/// <summary>Payload of <c>policy.published</c> and <c>policy.rolled_back</c>. Ids only.</summary>
public sealed record PolicyVersionPublished(Guid PolicyId, int Version);

/// <summary>FR-APP-005: what modules 007 and 008 need of permissions to restrict a scope. Committed data of one organization, on its own connection.</summary>
public interface IScopePermissionCheck
{
    /// <summary>Which of <paramref name="keys"/> are not permissions the organization registered.</summary>
    Task<IReadOnlyList<string>> UnregisteredAsync(Guid organizationId, IReadOnlyCollection<string> keys, CancellationToken cancellationToken);

    /// <summary>The registered permissions a person holds now.</summary>
    Task<IReadOnlySet<string>> HeldAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);
}

/// <summary>The scopes that ask for authorization claims in a token (FR-AZ-001). Each names its claim.</summary>
public static class ClaimScopes
{
    public const string Roles = "roles";
    public const string Permissions = "permissions";
    public const string Groups = "groups";

    /// <summary>The claim naming the claims that were left out because they were too large.</summary>
    public const string OmittedClaim = "claims_omitted";
}

/// <summary>A person's claims: null when its scope was not asked for or it was left out as too large (then named in <c>Omitted</c>).</summary>
public sealed record TokenClaims(IReadOnlyList<string>? Roles, IReadOnlyList<string>? Permissions, IReadOnlyList<string>? Groups, IReadOnlyList<string> Omitted);

/// <summary>FR-AZ-001: what module 007 puts into a person's tokens and userinfo. Committed data of one organization, on its own connection.</summary>
public interface IClaimsResolver
{
    Task<TokenClaims> ResolveAsync(Guid organizationId, Guid userId, IReadOnlyCollection<string> scopes, CancellationToken cancellationToken);
}
