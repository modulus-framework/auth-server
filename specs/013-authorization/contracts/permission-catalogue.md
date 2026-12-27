# Control-plane permission catalogue (FR-AZ-002)

> Fixed in code; built-in roles are immutable; custom roles may only compose permissions from this catalogue (grant-ceiling rule: nobody can grant a permission they do not hold). Generated from the `x-required-permission` extension of every `specs/*/contracts/openapi.yaml` on 2026-11-20; the OpenAPI files and this table must stay in sync (CI check proposed in task T-final of module 013).
> The default role mapping follows the capability matrix in `docs/requirements/SRS.md` §3. `authz.evaluate` is not a control-plane permission: it is an OAuth scope for resource-server clients (FR-AZ-004).
> Unit Admin permissions apply only to members of the administrator's own unit: they come from the `unit-admin` membership of a unit, not from a role assignment, and the user, session and device rows are not given yet (specs/005-units-groups/spec.md section 7). Platform roles have no access to organization end-user data except through break-glass (A-10).

| Permission | Modules | Built-in roles granted |
|---|---|---|
| `api.read` | 016 | organization-owner, organization-admin, auditor |
| `app.assign` | 005 | organization-owner, organization-admin, app-admin |
| `app.create` | 008 | organization-owner, organization-admin, app-admin |
| `app.delete` | 008 | organization-owner, organization-admin, app-admin |
| `app.policy.manage` | 008 | organization-owner, organization-admin, app-admin |
| `app.read` | 008 | organization-owner, organization-admin, app-admin, auditor |
| `app.secret.rotate` | 008 | organization-owner, organization-admin, app-admin |
| `app.update` | 008 | organization-owner, organization-admin, app-admin |
| `audit.export` | 015 | organization-owner, organization-admin, security-admin |
| `audit.read` | 015 | organization-owner, organization-admin, security-admin, auditor |
| `audit.retention.read` | 015 | organization-owner, organization-admin, security-admin, auditor |
| `audit.retention.update` | 015 | organization-owner, organization-admin, security-admin |
| `audit.verify` | 015 | platform-owner, platform-admin, organization-owner, organization-admin, security-admin, auditor |
| `branding.read` | 019 | organization-owner, organization-admin, auditor |
| `branding.update` | 019 | organization-owner, organization-admin |
| `consent.read` | 012 | organization-owner, organization-admin, security-admin, auditor |
| `consent.revoke` | 012 | organization-owner, organization-admin, security-admin |
| `decision.read` | 013 | organization-owner, organization-admin, security-admin, auditor |
| `device.approve` | 011 | organization-owner, organization-admin, security-admin, unit-admin |
| `device.policy_reset.approve` | 011 | platform-owner, platform-admin |
| `device.policy_reset.request` | 011 | platform-owner, platform-admin |
| `device.policy.manage` | 011 | organization-owner, organization-admin, security-admin |
| `device.read` | 011 | organization-owner, organization-admin, security-admin, unit-admin, auditor |
| `device.revoke` | 011 | organization-owner, organization-admin, security-admin, unit-admin |
| `group.create` | 005 | organization-owner, organization-admin |
| `group.delete` | 005 | organization-owner, organization-admin |
| `group.member.manage` | 005 | organization-owner, organization-admin, unit-admin |
| `group.read` | 005 | organization-owner, organization-admin, unit-admin, auditor |
| `group.update` | 005 | organization-owner, organization-admin |
| `idp.manage` | 014 | organization-owner, organization-admin, security-admin |
| `idp.read` | 014 | organization-owner, organization-admin, security-admin, auditor |
| `key.policy.update` | 006 | platform-owner, platform-admin, security-admin |
| `key.read` | 006 | platform-owner, platform-admin, security-admin, auditor |
| `key.revoke` | 006 | platform-owner, platform-admin, security-admin |
| `key.read_tenant` | 006 | platform-owner |
| `key.revoke_tenant` | 006 | platform-owner |
| `key.rotate` | 006 | platform-owner, platform-admin, security-admin |
| `mfa.history.read` | 010 | organization-owner, organization-admin, security-admin, auditor |
| `mfa.policy.read` | 010 | organization-owner, organization-admin, security-admin, auditor |
| `mfa.policy.update` | 010 | organization-owner, organization-admin, security-admin |
| `notification.delivery.read` | 003 | organization-owner, organization-admin, auditor |
| `notification.delivery.retry` | 003 | organization-owner, organization-admin |
| `notification.settings.read` | 003 | organization-owner, organization-admin, auditor |
| `notification.settings.update` | 003 | organization-owner, organization-admin |
| `notification.template.read` | 003 | organization-owner, organization-admin, auditor |
| `notification.template.update` | 003 | organization-owner, organization-admin |
| `unit.create` | 005 | organization-owner, organization-admin |
| `unit.delete` | 005 | organization-owner, organization-admin |
| `unit.member.manage` | 005 | organization-owner, organization-admin, unit-admin |
| `unit.policy.manage` | 005 | organization-owner, organization-admin |
| `unit.read` | 005 | organization-owner, organization-admin, unit-admin, auditor |
| `unit.update` | 005 | organization-owner, organization-admin, unit-admin |
| `permission.manage` | 013 | organization-owner, organization-admin, security-admin, app-admin |
| `platform.admin.manage` | 002 | platform-owner |
| `platform.admin.read` | 002 | platform-owner, platform-admin, auditor |
| `platform.breakglass.approve` | 002 | platform-owner, platform-admin |
| `platform.breakglass.request` | 002 | platform-owner, platform-admin |
| `platform.client_secret.rotate` | 008 | platform-owner |
| `platform.health.read` | 002 | platform-owner, platform-admin, auditor |
| `platform.maintenance.manage` | 002 | platform-owner, platform-admin |
| `platform.reserved_slugs.manage` | 001 | platform-owner |
| `platform.settings.read` | 002 | platform-owner, platform-admin, auditor |
| `platform.settings.update` | 002 | platform-owner, platform-admin |
| `platform.stats.read` | 002,020 | platform-owner, platform-admin, auditor |
| `policy.manage` | 013 | organization-owner, organization-admin, security-admin |
| `policy.publish` | 013 | organization-owner, organization-admin, security-admin |
| `policy.read` | 013 | organization-owner, organization-admin, security-admin, auditor |
| `organization.archive` | 001 | platform-owner, platform-admin |
| `organization.breakglass.revoke` | 002 | organization-owner |
| `organization.config.export` | 001 | organization-owner, organization-admin |
| `organization.config.import` | 001 | platform-owner, platform-admin |
| `organization.create` | 001 | platform-owner, platform-admin |
| `organization.delete` | 001 | platform-owner, platform-admin |
| `organization.legal_hold.manage` | 001 | platform-owner |
| `organization.owner_recovery.approve` | 001 | platform-owner, platform-admin |
| `organization.owner_recovery.cancel` | 001 | organization-owner |
| `organization.owner_recovery.request` | 001 | platform-owner, platform-admin |
| `organization.read` | 001 | platform-owner, platform-admin, organization-owner, organization-admin, security-admin, app-admin, unit-admin, auditor |
| `organization.restore` | 001 | platform-owner, platform-admin |
| `organization.settings.read` | 001 | platform-owner, platform-admin, organization-owner, organization-admin, security-admin, app-admin, unit-admin, auditor |
| `organization.settings.update` | 001 | organization-owner, organization-admin, security-admin |
| `organization.suspend` | 001 | platform-owner, platform-admin |
| `organization.update` | 001 | organization-owner, organization-admin |
| `report.read` | 016 | organization-owner, organization-admin, security-admin, auditor |
| `report.request` | 016 | organization-owner, organization-admin, security-admin |
| `resource.create` | 008 | organization-owner, organization-admin, app-admin |
| `resource.delete` | 008 | organization-owner, organization-admin, app-admin |
| `resource.read` | 008 | organization-owner, organization-admin, app-admin, auditor |
| `resource.update` | 008 | organization-owner, organization-admin, app-admin |
| `role.assign` | 005,013 | organization-owner, organization-admin, security-admin |
| `role.manage` | 013 | organization-owner, organization-admin, security-admin, app-admin |
| `role.read` | 013 | organization-owner, organization-admin, security-admin, app-admin, auditor |
| `scope.create` | 008 | organization-owner, organization-admin, app-admin |
| `scope.delete` | 008 | organization-owner, organization-admin, app-admin |
| `scope.read` | 008 | organization-owner, organization-admin, app-admin, auditor |
| `scope.update` | 008 | organization-owner, organization-admin, app-admin |
| `session.policy.read` | 011 | organization-owner, organization-admin, security-admin, auditor |
| `session.policy.update` | 011 | organization-owner, organization-admin, security-admin |
| `session.read` | 011 | organization-owner, organization-admin, security-admin, unit-admin, auditor |
| `session.revoke` | 011 | organization-owner, organization-admin, security-admin, unit-admin |
| `session.revoke_all` | 011 | organization-owner, security-admin |
| `session.revoke_tenant` | 011 | platform-owner |
| `stats.read` | 020 | organization-owner, organization-admin, auditor |
| `user.activate` | 004 | organization-owner, organization-admin, security-admin |
| `user.archive` | 004 | organization-owner, organization-admin |
| `user.bulk` | 004 | organization-owner, organization-admin |
| `user.create` | 004 | organization-owner, organization-admin |
| `user.deactivate` | 004 | organization-owner, organization-admin, security-admin |
| `user.delete` | 004 | organization-owner, organization-admin |
| `user.export` | 004 | organization-owner, organization-admin |
| `user.import` | 004 | organization-owner, organization-admin |
| `user.invite` | 004 | organization-owner, organization-admin, security-admin |
| `user.require_password_change` | 004 | organization-owner, organization-admin, security-admin |
| `user.mfa.reset` | 010 | organization-owner, organization-admin, security-admin |
| `user.read` | 004 | organization-owner, organization-admin, security-admin, unit-admin, auditor |
| `user.restore` | 004 | organization-owner, organization-admin |
| `user.schema.read` | 004 | organization-owner, organization-admin |
| `user.schema.update` | 004 | organization-owner, organization-admin |
| `user.suspend` | 004 | organization-owner, organization-admin, security-admin |
| `user.unlock` | 004 | organization-owner, organization-admin, security-admin |
| `user.update` | 004 | organization-owner, organization-admin |
| `webhook.manage` | 016 | organization-owner, organization-admin |
| `webhook.read` | 016 | organization-owner, organization-admin, auditor |

Built-in roles: `platform-owner`, `platform-admin`, `organization-owner`, `organization-admin`, `security-admin`, `app-admin`, `unit-admin`, `auditor`.
