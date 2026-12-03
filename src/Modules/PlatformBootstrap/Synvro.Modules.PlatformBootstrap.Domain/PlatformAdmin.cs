using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.PlatformBootstrap.Domain;

public enum PlatformRole
{
    PlatformOwner,
    PlatformAdmin,
    PlatformSecurity,
    PlatformAuditor,
}

public enum PlatformAdminStatus
{
    Invited,
    Active,
    Disabled,
}

public static class PlatformRoles
{
    public static string ToWire(PlatformRole role) => role switch
    {
        PlatformRole.PlatformOwner => "platform-owner",
        PlatformRole.PlatformAdmin => "platform-admin",
        PlatformRole.PlatformSecurity => "platform-security",
        PlatformRole.PlatformAuditor => "platform-auditor",
        _ => throw new ArgumentOutOfRangeException(nameof(role)),
    };

    public static bool TryParse(string? value, out PlatformRole role)
    {
        role = value switch
        {
            "platform-owner" => PlatformRole.PlatformOwner,
            "platform-admin" => PlatformRole.PlatformAdmin,
            "platform-security" => PlatformRole.PlatformSecurity,
            "platform-auditor" => PlatformRole.PlatformAuditor,
            _ => default,
        };
        return value is "platform-owner" or "platform-admin" or "platform-security" or "platform-auditor";
    }
}

/// <summary>
/// A platform administrator: a user of the Platform Organization with a platform role (FR-PLT-003). The platform always keeps at least one <c>Active</c> owner; the caller supplies
/// the current number of active owners, read under a lock, so concurrent demotions cannot both succeed.
/// </summary>
public sealed class PlatformAdmin
{
    private PlatformAdmin(Guid id, Guid userRef, PlatformRole role, PlatformAdminStatus status, Guid? invitedBy, int rowVersion, DateTimeOffset? createdAt = null)
    {
        CreatedAt = createdAt;
        Id = id;
        UserRef = userRef;
        Role = role;
        Status = status;
        InvitedBy = invitedBy;
        RowVersion = rowVersion;
    }

    public Guid Id { get; }

    public Guid UserRef { get; }

    public PlatformRole Role { get; private set; }

    public PlatformAdminStatus Status { get; private set; }

    public Guid? InvitedBy { get; }

    public int RowVersion { get; }

    /// <summary>When it was stored; null on one not read from storage.</summary>
    public DateTimeOffset? CreatedAt { get; }

    public bool IsActiveOwner => Status == PlatformAdminStatus.Active && Role == PlatformRole.PlatformOwner;

    public static PlatformAdmin Invite(Guid userRef, PlatformRole role, Guid? invitedBy) =>
        new(Guid.CreateVersion7(), userRef, role, PlatformAdminStatus.Invited, invitedBy, 1);

    /// <summary>The first owner created by setup is active from the start.</summary>
    public static PlatformAdmin FirstOwner(Guid userRef) =>
        new(Guid.CreateVersion7(), userRef, PlatformRole.PlatformOwner, PlatformAdminStatus.Active, null, 1);

    public static PlatformAdmin Rehydrate(Guid id, Guid userRef, PlatformRole role, PlatformAdminStatus status, Guid? invitedBy, int rowVersion, DateTimeOffset? createdAt = null) =>
        new(id, userRef, role, status, invitedBy, rowVersion, createdAt);

    public Result Activate() => Status == PlatformAdminStatus.Invited
        ? Do(() => Status = PlatformAdminStatus.Active)
        : Result.Failure(Error.Conflict("platform.admin_invalid_state", "Only an invited administrator can be activated."));

    public Result ChangeRole(PlatformRole role, int activeOwnerCount)
    {
        if (Status == PlatformAdminStatus.Disabled)
        {
            return Result.Failure(Error.Conflict("platform.admin_invalid_state", "A disabled administrator cannot be changed."));
        }

        if (IsActiveOwner && role != PlatformRole.PlatformOwner && activeOwnerCount <= 1)
        {
            return LastOwner();
        }

        return Do(() => Role = role);
    }

    public Result Disable(int activeOwnerCount)
    {
        if (Status == PlatformAdminStatus.Disabled)
        {
            return Result.Success();
        }

        if (IsActiveOwner && activeOwnerCount <= 1)
        {
            return LastOwner();
        }

        return Do(() => Status = PlatformAdminStatus.Disabled);
    }

    private static Result Do(Action action)
    {
        action();
        return Result.Success();
    }

    private static Result LastOwner() => Result.Failure(Error.Conflict("owner.last_owner", "The last active platform owner cannot be demoted or disabled."));
}
