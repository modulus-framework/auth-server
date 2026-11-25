# Contracts: Management API and platform services

> Contract-first (Constitution VII): these endpoints and events are the review surface. Detailed request/response schemas live in [`openapi.yaml`](openapi.yaml) in this folder (shared components in `docs/architecture/api/openapi-common.yaml`), diffed in CI. Errors are RFC 9457 problem details with stable codes; list endpoints use cursor pagination; creating POSTs accept `Idempotency-Key`.

## Endpoints

- GET /admin/v1/openapi.json · GET /docs
- CRUD /admin/v1/organizations/{id}/webhooks · POST …/webhooks/{wid}:rotate-secret|:test
- GET …/webhooks/{wid}/deliveries · POST …/deliveries/{did}:replay
- GET /admin/v1/organizations/{id}/api-usage
- POST /admin/v1/organizations/{id}/reports/{type} · GET …/reports/{rid}

## Integration events published

- `webhook.delivery_failed`
- `api.rate_limited`

Event envelope (all events): `{ id, type, occurredAt, organizationId, correlationId, actor, data }`; `data` never contains secrets or PII beyond ids (Constitution IV).
