# Contracts: Units and groups

> Contract-first (Constitution VII): these endpoints and events are the review surface. Detailed request/response schemas live in [`openapi.yaml`](openapi.yaml) in this folder (shared components in `docs/architecture/api/openapi-common.yaml`), diffed in CI. Errors are RFC 9457 problem details with stable codes; list endpoints use cursor pagination; creating POSTs accept `Idempotency-Key`.

## Endpoints

- POST|GET /admin/v1/organizations/{id}/units
- GET|PATCH|DELETE …/units/{unitId}
- POST|DELETE …/units/{unitId}/members
- POST …/units/{unitId}/invitations · POST /auth/accept-invitation
- POST|GET …/groups · PATCH|DELETE …/groups/{gid}
- POST|DELETE …/groups/{gid}/members
- PUT …/groups/{gid}/role-assignments · PUT …/groups/{gid}/application-assignments
- PUT …/units/{unitId}/policy

## Integration events published

- `unit.created|updated|deleted`
- `unit.member_added|removed`
- `group.created|deleted`
- `group.membership_changed`

Event envelope (all events): `{ id, type, occurredAt, organizationId, correlationId, actor, data }`; `data` never contains secrets or PII beyond ids (Constitution IV).
