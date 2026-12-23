namespace Synvro.Modules.UnitsGroups.Contracts;

/// <summary>Who administers which unit (FR-ORG-001). Module 013 uses it for permissions held in one unit only. Each call reads in a transaction of its own.</summary>
public interface IUnitAdminDirectory
{
    /// <summary>The enabled units of this organization in which the person is a <c>unit-admin</c>. The units below them are not included.</summary>
    Task<IReadOnlyList<Guid>> AdministeredUnitsAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);

    /// <summary>The unit a group is in; null for a group of the organization as a whole, or no such group.</summary>
    Task<Guid?> UnitOfGroupAsync(Guid organizationId, Guid groupId, CancellationToken cancellationToken);
}
