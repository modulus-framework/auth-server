# Contracts: Platform foundation

> Contract-first (Constitution VII): these endpoints and events are the review surface. Detailed request/response schemas live in [`openapi.yaml`](openapi.yaml) in this folder (shared components in `docs/architecture/api/openapi-common.yaml`), diffed in CI. Errors are RFC 9457 problem details with stable codes; list endpoints use cursor pagination; creating POSTs accept `Idempotency-Key`.

## Endpoints

- GET /health/live — liveness
- GET /health/ready — readiness (PostgreSQL, Valkey, OpenBao, migrations)
- GET /metrics — Prometheus scrape (internal listener only)

## Integration events published

- `(none)`

Event envelope (all events): `{ id, type, occurredAt, organizationId, correlationId, actor, data }`; `data` never contains secrets or PII beyond ids (Constitution IV).
