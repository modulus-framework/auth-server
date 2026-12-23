namespace Synvro.Modules.UnitsGroups.Contracts;

/// <summary>The roles people hold through groups (FR-ORG-004). Module 013 adds them to the directly assigned ones.</summary>
public interface IGroupDirectory
{
    /// <summary>
    /// The roles the person holds through the groups they are in and the groups those are inside, in this organization only. Read in a transaction of its own, so it may be asked
    /// before a unit of work exists (authorization).
    /// </summary>
    Task<IReadOnlyList<string>> RoleRefsOfMemberAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);

    /// <summary>Whether the person is in a group assigned to the application, or in a group inside one (FR-APP-004). No without an implementation.</summary>
    Task<bool> IsAssignedToApplicationAsync(Guid organizationId, Guid userId, Guid applicationId, CancellationToken cancellationToken) => Task.FromResult(false);
}

/// <summary>Whether a role is held by any group of the current organization, asked inside the current unit of work (a held role is not deleted).</summary>
public interface IGroupRoleUsage
{
    Task<bool> IsLinkedAsync(string roleRef, CancellationToken cancellationToken);
}
