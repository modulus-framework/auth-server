namespace Synvro.Modules.UnitsGroups.Contracts;

/// <summary>
/// What a person's units ask of their sign-in (FR-ORG-005). A sign-in happens in no unit, so the strictest of all applies: a unit the person is a member of, and every unit above it.
/// It only ever adds to what the organization and the application ask.
/// </summary>
public interface IUnitSignInPolicy
{
    Task<bool> IsMfaRequiredAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken);
}
