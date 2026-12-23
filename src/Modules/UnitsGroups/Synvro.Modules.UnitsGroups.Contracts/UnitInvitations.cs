namespace Synvro.Modules.UnitsGroups.Contracts;

/// <summary>
/// The invited person's side of a unit invitation (FR-ORG-002, AS-ORG-03), for the sign-in pages. The caller has established the signed-in user. Every way a link can fail is the same answer.
/// </summary>
public interface IUnitInvitationPort
{
    /// <summary>The unit the link invites this person to, or null when the link cannot be used by them. Changes nothing.</summary>
    Task<string?> PeekAsync(Guid userId, string token, CancellationToken cancellationToken);

    /// <summary>Makes the person a member; false when the link cannot be used by them. A link is used once.</summary>
    Task<bool> AcceptAsync(Guid userId, string token, CancellationToken cancellationToken);
}
