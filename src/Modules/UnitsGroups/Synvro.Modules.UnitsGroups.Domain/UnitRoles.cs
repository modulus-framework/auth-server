namespace Synvro.Modules.UnitsGroups.Domain;

/// <summary>Roles of a member inside a unit (FR-ORG-002). A unit administrator manages the unit and its members; the permissions behind the role are module 013's.</summary>
public static class UnitRoles
{
    public const string Member = "member";

    public const string UnitAdmin = "unit-admin";

    public static bool IsValid(string? role) => role is Member or UnitAdmin;
}
