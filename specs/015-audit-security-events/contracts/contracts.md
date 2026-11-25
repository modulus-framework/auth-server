# Contracts: Audit and security events

> Contract-first (Constitution VII): these endpoints and events are the review surface. Detailed request/response schemas live in [`openapi.yaml`](openapi.yaml) in this folder (shared components in `docs/architecture/api/openapi-common.yaml`), diffed in CI. Errors are RFC 9457 problem details with stable codes; list endpoints use cursor pagination; creating POSTs accept `Idempotency-Key`.

## Endpoints

- GET /admin/v1/organizations/{id}/audit-events (filters, cursor)
- POST /admin/v1/organizations/{id}/audit-events:export
- POST /admin/v1/audit:verify?from=&to=
- GET /admin/v1/organizations/{id}/security-events
- GET|PUT /admin/v1/organizations/{id}/retention-policy

## Integration events published

- `audit.exported`
- `security.event_raised`

Event envelope (all events): `{ id, type, occurredAt, organizationId, correlationId, actor, data }`; `data` never contains secrets or PII beyond ids (Constitution IV).
