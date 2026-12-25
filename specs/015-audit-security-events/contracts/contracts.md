# Contracts: Audit and security events

> Contract-first (Constitution VII): these endpoints and events are the review surface. Detailed request/response schemas live in [`openapi.yaml`](openapi.yaml) in this folder (shared components in `docs/architecture/api/openapi-common.yaml`), diffed in CI. Errors are RFC 9457 problem details with stable codes; list endpoints use cursor pagination; creating POSTs accept `Idempotency-Key`.

## Endpoints

- GET /admin/v1/organizations/{id}/audit-events (filters, cursor)
- POST /admin/v1/organizations/{id}/audit-events:export
- POST /admin/v1/audit:verify?from=&to=
- GET /admin/v1/organizations/{id}/security-events
- GET|PUT /admin/v1/organizations/{id}/retention-policy

**Built (2026-12-25):** export (request, job, download), the security events list and the retention policy. `classes` is a list of `{class, days}` with `class` `audit` or `security_events` and `days` from 365; a class left out is kept forever. `If-Match` is required; `"0"` before anything was set.

**Built (2026-11-28):** the audit-events search and `audit:verify`. Export, security events and the retention policy are not built, and neither event below is published yet.

## Integration events published

- `audit.exported`
- `security.event_raised`

Event envelope (all events): `{ id, type, occurredAt, organizationId, correlationId, actor, data }`; `data` never contains secrets or PII beyond ids (Constitution IV).
