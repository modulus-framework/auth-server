# Contracts: Notifications

> Contract-first (Constitution VII): these endpoints and events are the review surface. Detailed request/response schemas live in [`openapi.yaml`](openapi.yaml) in this folder (shared components in `docs/architecture/api/openapi-common.yaml`), diffed in CI. Errors are RFC 9457 problem details with stable codes; list endpoints use cursor pagination; creating POSTs accept `Idempotency-Key`.

## Endpoints

- GET|PUT /admin/v1/organizations/{id}/notifications/email — SMTP settings (secret by reference)
- GET|PUT /admin/v1/organizations/{id}/templates/{key}/{locale}
- POST /admin/v1/organizations/{id}/templates/{key}/{locale}:preview
- GET /admin/v1/organizations/{id}/notifications/deliveries
- ~~POST /admin/v1/organizations/{id}/notifications/deliveries/{id}:retry~~ — not built: a dead-lettered message no longer holds its payload (FR-NTF-004), see open-questions.md

## Contracts consumed by other modules

- `ITemplateStore` (get/save/preview a template by `key` + `locale`, with the same allow-list validation as FR-NTF-003): used by 019 for organization email template editing. 019 never writes to the `notify` schema.

## Integration events published

- `notification.delivered`
- `notification.failed`
- `notification.dead_lettered`

Event envelope (all events): `{ id, type, occurredAt, organizationId, correlationId, actor, data }`; `data` never contains secrets or PII beyond ids (Constitution IV).
