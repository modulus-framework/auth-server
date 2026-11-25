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

/// <summary>Gives a client one built-in role in an organization, for bootstrap code only (the first admin client, before any person can assign roles). Repeating it changes nothing. Platform roles are refused.</summary>
public interface IBootstrapRolePort
{
    Task AssignClientRoleAsync(Guid organizationId, Guid applicationId, string roleRef, CancellationToken cancellationToken);
}

