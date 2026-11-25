# Contracts: Authorization: RBAC and basic ABAC

> Contract-first (Constitution VII): these endpoints and events are the review surface. Detailed request/response schemas live in [`openapi.yaml`](openapi.yaml) in this folder (shared components in `docs/architecture/api/openapi-common.yaml`), diffed in CI. Errors are RFC 9457 problem details with stable codes; list endpoints use cursor pagination; creating POSTs accept `Idempotency-Key`.

## Endpoints

- CRUD /admin/v1/organizations/{id}/roles · /permissions
- PUT /admin/v1/organizations/{id}/role-assignments (user|group, scope)
- GET /admin/v1/me/capabilities
- CRUD /admin/v1/organizations/{id}/policies · POST …/policies/{pid}/versions
- POST …/policies/{pid}/versions/{v}:test|:publish|:rollback
- POST /authz/v1/decisions:evaluate (client credentials, scope authz.evaluate)
- GET /admin/v1/organizations/{id}/decisions (log)

## Contracts consumed by other modules

- `IClaimsResolver` (organization, subject, requested scopes → `roles`, `permissions` and optional `groups` claims, with the size guard of FR-AZ-001): used by 007 for role/group claim mappers. 013 never depends on 007.

## Integration events published

- `rbac.defaults_seeded` (published as `organization.provisioning_step_completed` with `step=rbac-defaults`, the event type being owned by 001 Contracts)
- `role.created|updated|deleted`
- `role.assigned|unassigned`
- `policy.published|rolled_back`
- `authz.decision_denied (sampled allows)`

Event envelope (all events): `{ id, type, occurredAt, organizationId, correlationId, actor, data }`; `data` never contains secrets or PII beyond ids (Constitution IV).
