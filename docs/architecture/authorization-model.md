# Authorization model (RBAC + ABAC)

> **Status:** Baseline · **Last updated:** 2026-11-19 · **Source:** spec-pack-plan.md, Part F5
> Values marked *(proposed)* are recommended defaults awaiting owner confirmation (see `docs/requirements/open-questions.md`).

**RBAC:** `permission = "<resource>.<action>"` (e.g. `orders.read`). Roles hold permissions, can inherit (acyclic, max depth 5 **(proposed)**), and are scoped at `organization`, `unit` or `application`. Assignments go to users or groups (group assignment resolves through nested membership, bounded depth).

**Admin permissions (control plane)** are a fixed, code-defined catalogue (`organization.create`, `user.suspend`, `app.secret.rotate`, `key.revoke`, `audit.read`, `device.read`, `device.approve`, `device.revoke`, `device.policy.manage`, …) mapped to built-in roles (device permissions: `organization-owner`, `organization-admin` and `security-admin` hold all four; `unit-admin` holds `device.read`/`device.approve`/`device.revoke` for its own unit's members; `auditor` holds `device.read`): `platform-owner`, `platform-admin`, `organization-owner`, `organization-admin`, `security-admin`, `app-admin`, `unit-admin`, `auditor`. Built-in roles are immutable. Custom roles can compose catalogue permissions.

**ABAC policy definition (versioned JSON, evaluated by a pure, side-effect-free engine):**
```json
{
  "schema": 1, "id": "orders-read-same-dept", "effect": "allow",
  "target": { "permissions": ["orders.read"], "resources": ["orders"] },
  "condition": {
    "all": [
      { "eq": [ { "attr": "subject.department_id" }, { "attr": "resource.department_id" } ] },
      { "gte": [ { "attr": "context.acr" }, "mfa" ] },
      { "within": [ { "attr": "context.time" }, "08:00", "18:00", "Asia/Dhaka" ] }
    ]
  }
}
```
- Operators (R1): `eq ne in contains gt gte lt lte within all any not exists`. No arbitrary code, loops or I/O. Max depth, max size and time budget are enforced.
- **Decision algorithm:** deny-by-default. Explicit `deny` wins over `allow`. Evaluation order is organization guard, RBAC permission check, then ABAC conditions. The organization guard is **outside** policy and non-overridable.
- `POST /authz/v1/decisions:evaluate` (for resource servers) takes `{subject, action, resource{type,id,attributes}, context}` and returns `{decision, reasons[], policyVersions[], decisionId}`. The decision is logged (sampled for allows, always for denies; configurable).
- Policy lifecycle: `draft → test (fixture cases must pass) → publish → rollback`. Publish is atomic and invalidates the cache by `policy_set_version`.
- A **simulation endpoint** evaluates a policy draft against supplied fixtures without persisting.
