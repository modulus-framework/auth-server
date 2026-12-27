namespace Synvro.Modules.Authorization.Domain;

/// <summary>Control-plane permission catalogue (FR-AZ-002). Generated from <c>specs/013-authorization/contracts/permission-catalogue.md</c>; the two must stay in sync (test CatalogueTests).</summary>
public static class PermissionCatalogue
{
    private static (string Permission, string[] Roles)[] Rows { get; } =
    [
        ("api.read", ["organization-owner", "organization-admin", "auditor"]),
        ("app.assign", ["organization-owner", "organization-admin", "app-admin"]),
        ("app.create", ["organization-owner", "organization-admin", "app-admin"]),
        ("app.delete", ["organization-owner", "organization-admin", "app-admin"]),
        ("app.policy.manage", ["organization-owner", "organization-admin", "app-admin"]),
        ("app.read", ["organization-owner", "organization-admin", "app-admin", "auditor"]),
        ("app.secret.rotate", ["organization-owner", "organization-admin", "app-admin"]),
        ("app.update", ["organization-owner", "organization-admin", "app-admin"]),
        ("audit.export", ["organization-owner", "organization-admin", "security-admin"]),
        ("audit.read", ["organization-owner", "organization-admin", "security-admin", "auditor"]),
        ("audit.retention.read", ["organization-owner", "organization-admin", "security-admin", "auditor"]),
        ("audit.retention.update", ["organization-owner", "organization-admin", "security-admin"]),
        ("audit.verify", ["platform-owner", "platform-admin", "organization-owner", "organization-admin", "security-admin", "auditor"]),
        ("branding.read", ["organization-owner", "organization-admin", "auditor"]),
        ("branding.update", ["organization-owner", "organization-admin"]),
        ("consent.read", ["organization-owner", "organization-admin", "security-admin", "auditor"]),
        ("consent.revoke", ["organization-owner", "organization-admin", "security-admin"]),
        ("decision.read", ["organization-owner", "organization-admin", "security-admin", "auditor"]),
        ("device.approve", ["organization-owner", "organization-admin", "security-admin", "unit-admin"]),
        ("device.policy_reset.approve", ["platform-owner", "platform-admin"]),
        ("device.policy_reset.request", ["platform-owner", "platform-admin"]),
        ("device.policy.manage", ["organization-owner", "organization-admin", "security-admin"]),
        ("device.read", ["organization-owner", "organization-admin", "security-admin", "unit-admin", "auditor"]),
        ("device.revoke", ["organization-owner", "organization-admin", "security-admin", "unit-admin"]),
        ("group.create", ["organization-owner", "organization-admin"]),
        ("group.delete", ["organization-owner", "organization-admin"]),
        ("group.member.manage", ["organization-owner", "organization-admin", "unit-admin"]),
        ("group.read", ["organization-owner", "organization-admin", "unit-admin", "auditor"]),
        ("group.update", ["organization-owner", "organization-admin"]),
        ("idp.manage", ["organization-owner", "organization-admin", "security-admin"]),
        ("idp.read", ["organization-owner", "organization-admin", "security-admin", "auditor"]),
        ("key.policy.update", ["platform-owner", "platform-admin", "security-admin"]),
        ("key.read", ["platform-owner", "platform-admin", "security-admin", "auditor"]),
        ("key.revoke", ["platform-owner", "platform-admin", "security-admin"]),
        ("key.read_tenant", ["platform-owner"]),
        ("key.revoke_tenant", ["platform-owner"]),
        ("key.rotate", ["platform-owner", "platform-admin", "security-admin"]),
        ("mfa.history.read", ["organization-owner", "organization-admin", "security-admin", "auditor"]),
        ("mfa.policy.read", ["organization-owner", "organization-admin", "security-admin", "auditor"]),
        ("mfa.policy.update", ["organization-owner", "organization-admin", "security-admin"]),
        ("notification.delivery.read", ["organization-owner", "organization-admin", "auditor"]),
        ("notification.delivery.retry", ["organization-owner", "organization-admin"]),
        ("notification.settings.read", ["organization-owner", "organization-admin", "auditor"]),
        ("notification.settings.update", ["organization-owner", "organization-admin"]),
        ("notification.template.read", ["organization-owner", "organization-admin", "auditor"]),
        ("notification.template.update", ["organization-owner", "organization-admin"]),
        ("unit.create", ["organization-owner", "organization-admin"]),
        ("unit.delete", ["organization-owner", "organization-admin"]),
        ("unit.member.manage", ["organization-owner", "organization-admin", "unit-admin"]),
        ("unit.policy.manage", ["organization-owner", "organization-admin"]),
        ("unit.read", ["organization-owner", "organization-admin", "unit-admin", "auditor"]),
        ("unit.update", ["organization-owner", "organization-admin", "unit-admin"]),
        ("permission.manage", ["organization-owner", "organization-admin", "security-admin", "app-admin"]),
        ("platform.admin.manage", ["platform-owner"]),
        ("platform.admin.read", ["platform-owner", "platform-admin", "auditor"]),
        ("platform.breakglass.approve", ["platform-owner", "platform-admin"]),
        ("platform.breakglass.request", ["platform-owner", "platform-admin"]),
        ("platform.client_secret.rotate", ["platform-owner"]),
        ("platform.health.read", ["platform-owner", "platform-admin", "auditor"]),
        ("platform.maintenance.manage", ["platform-owner", "platform-admin"]),
        ("platform.reserved_slugs.manage", ["platform-owner"]),
        ("platform.settings.read", ["platform-owner", "platform-admin", "auditor"]),
        ("platform.settings.update", ["platform-owner", "platform-admin"]),
        ("platform.stats.read", ["platform-owner", "platform-admin", "auditor"]),
        ("policy.manage", ["organization-owner", "organization-admin", "security-admin"]),
        ("policy.publish", ["organization-owner", "organization-admin", "security-admin"]),
        ("policy.read", ["organization-owner", "organization-admin", "security-admin", "auditor"]),
        ("organization.archive", ["platform-owner", "platform-admin"]),
        ("organization.breakglass.revoke", ["organization-owner"]),
        ("organization.config.export", ["organization-owner", "organization-admin"]),
        ("organization.config.import", ["platform-owner", "platform-admin"]),
        ("organization.create", ["platform-owner", "platform-admin"]),
        ("organization.delete", ["platform-owner", "platform-admin"]),
        ("organization.legal_hold.manage", ["platform-owner"]),
        ("organization.owner_recovery.approve", ["platform-owner", "platform-admin"]),
        ("organization.owner_recovery.cancel", ["organization-owner"]),
        ("organization.owner_recovery.request", ["platform-owner", "platform-admin"]),
        ("organization.read", ["platform-owner", "platform-admin", "organization-owner", "organization-admin", "security-admin", "app-admin", "unit-admin", "auditor"]),
        ("organization.restore", ["platform-owner", "platform-admin"]),
        ("organization.settings.read", ["platform-owner", "platform-admin", "organization-owner", "organization-admin", "security-admin", "app-admin", "unit-admin", "auditor"]),
        ("organization.settings.update", ["organization-owner", "organization-admin", "security-admin"]),
        ("organization.suspend", ["platform-owner", "platform-admin"]),
        ("organization.update", ["organization-owner", "organization-admin"]),
        ("report.read", ["organization-owner", "organization-admin", "security-admin", "auditor"]),
        ("report.request", ["organization-owner", "organization-admin", "security-admin"]),
        ("resource.create", ["organization-owner", "organization-admin", "app-admin"]),
        ("resource.delete", ["organization-owner", "organization-admin", "app-admin"]),
        ("resource.read", ["organization-owner", "organization-admin", "app-admin", "auditor"]),
        ("resource.update", ["organization-owner", "organization-admin", "app-admin"]),
        ("role.assign", ["organization-owner", "organization-admin", "security-admin"]),
        ("role.manage", ["organization-owner", "organization-admin", "security-admin", "app-admin"]),
        ("role.read", ["organization-owner", "organization-admin", "security-admin", "app-admin", "auditor"]),
        ("scope.create", ["organization-owner", "organization-admin", "app-admin"]),
        ("scope.delete", ["organization-owner", "organization-admin", "app-admin"]),
        ("scope.read", ["organization-owner", "organization-admin", "app-admin", "auditor"]),
        ("scope.update", ["organization-owner", "organization-admin", "app-admin"]),
        ("session.policy.read", ["organization-owner", "organization-admin", "security-admin", "auditor"]),
        ("session.policy.update", ["organization-owner", "organization-admin", "security-admin"]),
        ("session.read", ["organization-owner", "organization-admin", "security-admin", "unit-admin", "auditor"]),
        ("session.revoke_all", ["organization-owner", "security-admin"]),
        ("session.revoke_tenant", ["platform-owner"]),
        ("session.revoke", ["organization-owner", "organization-admin", "security-admin", "unit-admin"]),
        ("stats.read", ["organization-owner", "organization-admin", "auditor"]),
        ("user.activate", ["organization-owner", "organization-admin", "security-admin"]),
        ("user.archive", ["organization-owner", "organization-admin"]),
        ("user.bulk", ["organization-owner", "organization-admin"]),
        ("user.create", ["organization-owner", "organization-admin"]),
        ("user.deactivate", ["organization-owner", "organization-admin", "security-admin"]),
        ("user.delete", ["organization-owner", "organization-admin"]),
        ("user.export", ["organization-owner", "organization-admin"]),
        ("user.import", ["organization-owner", "organization-admin"]),
        ("user.invite", ["organization-owner", "organization-admin", "security-admin"]),
        ("user.require_password_change", ["organization-owner", "organization-admin", "security-admin"]),
        ("user.mfa.reset", ["organization-owner", "organization-admin", "security-admin"]),
        ("user.read", ["organization-owner", "organization-admin", "security-admin", "unit-admin", "auditor"]),
        ("user.restore", ["organization-owner", "organization-admin"]),
        ("user.schema.read", ["organization-owner", "organization-admin"]),
        ("user.schema.update", ["organization-owner", "organization-admin"]),
        ("user.suspend", ["organization-owner", "organization-admin", "security-admin"]),
        ("user.unlock", ["organization-owner", "organization-admin", "security-admin"]),
        ("user.update", ["organization-owner", "organization-admin"]),
        ("webhook.manage", ["organization-owner", "organization-admin"]),
        ("webhook.read", ["organization-owner", "organization-admin", "auditor"]),
    ];

    public static IReadOnlyDictionary<string, string[]> BuiltInRolePermissions { get; } = Build();

    private static Dictionary<string, string[]> Build()
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (permission, roles) in Rows)
        {
            foreach (var role in roles)
            {
                if (!map.TryGetValue(role, out var list)) { map[role] = list = []; }
                list.Add(permission);
            }
        }
        return map.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray(), StringComparer.Ordinal);
    }

    public const string UnitAdminRole = "unit-admin";

    /// <summary>
    /// What a <c>unit-admin</c> membership gives in that unit. The built-in role also lists user, session and device permissions; those are not given until they can be limited to the
    /// members of the unit.
    /// </summary>
    public static IReadOnlyList<string> UnitAdministratorPermissions { get; } = ["unit.read", "unit.update", "unit.member.manage", "group.read", "group.member.manage"];

    public static bool HeldByUnitAdministrators(string permission) => UnitAdministratorPermissions.Contains(permission, StringComparer.Ordinal);

    public static IEnumerable<string> All => Rows.Select(r => r.Permission);

    public static bool Exists(string permission) => Rows.Any(r => r.Permission == permission);
}
