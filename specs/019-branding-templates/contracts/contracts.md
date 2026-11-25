# Contracts: Branding and templates

> Contract-first (Constitution VII): these endpoints and events are the review surface. Detailed request/response schemas live in [`openapi.yaml`](openapi.yaml) in this folder (shared components in `docs/architecture/api/openapi-common.yaml`), diffed in CI. Errors are RFC 9457 problem details with stable codes; list endpoints use cursor pagination; creating POSTs accept `Idempotency-Key`.

## Endpoints

- GET|PUT /admin/v1/organizations/{id}/branding
- POST /admin/v1/organizations/{id}/branding/assets (multipart, validated)
- POST …/templates/{key}/{locale}:preview

## Integration events published

- `branding.changed`

Event envelope (all events): `{ id, type, occurredAt, organizationId, correlationId, actor, data }`; `data` never contains secrets or PII beyond ids (Constitution IV).
