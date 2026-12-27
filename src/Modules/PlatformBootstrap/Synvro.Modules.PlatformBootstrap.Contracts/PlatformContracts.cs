using System.Data.Common;
using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.PlatformBootstrap.Contracts;

public static class PlatformEventTypes
{
    public const string SetupCompleted = "platform.setup_completed";
    public const string AdminChanged = "platform.admin_changed";

    /// <summary>An administrator was invited, or the invitation was sent again (FR-PLT-003). Carries the administrator's id only, never the address.</summary>
    public const string AdminInvitationRequested = "platform.admin_invitation_requested";
}

public sealed record PlatformAdminInvitationRequested(Guid AdminId);

/// <summary>The invitation to send now. <c>Email</c> is the address given with the invitation; <c>RequestId</c> is new each time it is sent again, so earlier links stop working.</summary>
public sealed record OpenPlatformAdminInvitation(Guid AdminId, Guid RequestId, Guid PlatformOrganizationId, Guid UserRef, string Email);

/// <summary>
/// The invitation of a platform administrator (FR-PLT-003), for the module that mails and redeems the link (004). The administrator's record decides whether a link still works:
/// accepting, sending again and disabling all change the same row, so only one of them can win. No other invitation activates an administrator.
/// </summary>
public interface IPlatformAdminInvitations
{
    /// <summary>Only while the administrator is <c>Invited</c>; null otherwise.</summary>
    Task<OpenPlatformAdminInvitation?> FindOpenAsync(Guid adminId, CancellationToken cancellationToken);

    /// <summary>Whether this user is an administrator still waiting to accept. Always false outside the Platform Organization.</summary>
    Task<bool> IsAwaitingAsync(Guid organizationId, Guid userRef, CancellationToken cancellationToken);

    /// <summary>
    /// Activates the administrator inside the caller's transaction, which runs as the application role with <c>app.organization_id</c> set to the Platform Organization, with its
    /// audit record. False when the request id is no longer the current one or the administrator is no longer <c>Invited</c>: the caller must then roll back.
    /// </summary>
    Task<bool> TryActivateAsync(DbTransaction transaction, Guid organizationId, Guid userRef, Guid requestId, string correlationId, DateTimeOffset now, CancellationToken cancellationToken);
}

public sealed record PlatformSetupCompleted(Guid PlatformOrganizationId, Guid OwnerUserRef);

public sealed record PlatformAdminChanged(Guid AdminId, Guid UserRef, string Role, string Status);

/// <summary>Body of <c>POST /setup/owner</c>. The password is passed to the identity module and is never stored, logged or audited here.</summary>
public sealed record SetupOwnerRequest(string SetupToken, string Email, string DisplayName, string Password);

public sealed record SetupResult(Guid PlatformOrganizationId);

/// <summary><c>Version</c> is what <c>If-Match</c> of a change names. The address and the creation time are given in the list only.</summary>
public sealed record PlatformAdminDto(Guid Id, Guid UserRef, string Role, string Status, int Version = 0, string? Email = null, DateTimeOffset? CreatedAt = null);

public sealed record PlatformAdminCreate(string Email, string Role);

public sealed record PlatformAdminPatch(string? Role, string? Status);

/// <summary>
/// What module 002 needs from the identity module (004): create the user of a platform administrator inside the Platform Organization. Implemented by module 004; until it
/// exists nothing is registered and setup and invitations fail closed with 503.
/// </summary>
public interface IPlatformIdentityPort
{
    /// <summary>Creates the first owner with a password credential. Returns the user id.</summary>
    Task<Result<Guid>> CreateOwnerAsync(Guid platformOrganizationId, string email, string displayName, string password, IReadOnlyList<string> organizationNames, CancellationToken cancellationToken);

    /// <summary>Creates an invited (not yet active) user and sends the invitation. Returns the user id.</summary>
    Task<Result<Guid>> InviteAsync(Guid platformOrganizationId, string email, CancellationToken cancellationToken);

    /// <summary>The addresses of these users of the current organization, which is the Platform Organization. Runs in the caller's unit of work; a user without one is absent.</summary>
    Task<IReadOnlyDictionary<Guid, string>> EmailsAsync(IReadOnlyList<Guid> userRefs, CancellationToken cancellationToken);
}

/// <summary>
/// What module 002 needs from module 013 during first-run setup: make the first human owner <c>organization-owner</c> of the Platform Organization, in the setup transaction. Not an API and
/// not usable to add a second owner. While nothing implements it, setup fails closed with 503.
/// </summary>
public interface IPlatformOwnerRolePort
{
    Task GrantAsync(Guid platformOrganizationId, Guid userRef, CancellationToken cancellationToken);
}

/// <summary>
/// What module 013 needs from module 002 to authorize platform administrators: the platform role of an <b>Active</b> administrator, but only when
/// <paramref name="organizationId"/> is the Platform Organization. Null for anyone else (unknown, disabled, or another organization).
/// </summary>
public interface IPlatformAdminRoleSource
{
    Task<string?> RoleOfAsync(Guid organizationId, Guid userRef, CancellationToken cancellationToken);
}

/// <summary>The user ids of the active <c>platform-owner</c> administrators when the organization is the Platform Organization; otherwise none. Committed data.</summary>
public interface IPlatformOwnerDirectory
{
    Task<IReadOnlyList<Guid>> OwnersAsync(Guid organizationId, CancellationToken cancellationToken);
}

/// <summary>A platform feature flag as given to <c>PUT /admin/v1/platform/feature-flags</c>; <c>Key</c> and <c>Enabled</c> are required and checked.</summary>
public sealed record FeatureFlagInput(string? Key, bool? Enabled, string? Description = null);

public sealed record FeatureFlagDto(
    string Key,
    bool Enabled,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Description = null);

public sealed record FeatureFlagPage(IReadOnlyList<FeatureFlagDto> Items, string? NextCursor);
