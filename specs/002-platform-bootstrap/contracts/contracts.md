# Contracts: Platform bootstrap and administrators

> Contract-first (Constitution VII): these endpoints and events are the review surface. Detailed request/response schemas live in [`openapi.yaml`](openapi.yaml) in this folder (shared components in `docs/architecture/api/openapi-common.yaml`), diffed in CI. Errors are RFC 9457 problem details with stable codes; list endpoints use cursor pagination; creating POSTs accept `Idempotency-Key`.

## Endpoints

- POST /setup/owner — one-time, requires setup token
- GET|PUT /admin/v1/platform/settings
- GET|POST|PATCH /admin/v1/platform/admins
- PUT /admin/v1/platform/maintenance
- GET|PUT /admin/v1/platform/feature-flags
- GET /admin/v1/platform/health
- GET /admin/v1/platform/stats
- POST /admin/v1/platform/break-glass (reason, ticket, organization, duration) · POST …/{id}:approve|:reject|:revoke · POST /admin/v1/organizations/{id}/break-glass/{gid}:revoke (organization owner)

## Integration events published

- `platform.setup_completed`
- `platform.admin_changed`
- `platform.admin_invitation_requested` (administrator id only)
- `platform.maintenance_changed`
- `platform.break_glass_requested|approved|rejected|granted|revoked|expired`

Event envelope (all events): `{ id, type, occurredAt, organizationId, correlationId, actor, data }`; `data` never contains secrets or PII beyond ids (Constitution IV).
