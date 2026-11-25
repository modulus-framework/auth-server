# Contracts: Reporting and dashboards

> Contract-first (Constitution VII): these endpoints and events are the review surface. Detailed request/response schemas live in [`openapi.yaml`](openapi.yaml) in this folder (shared components in `docs/architecture/api/openapi-common.yaml`), diffed in CI. Errors are RFC 9457 problem details with stable codes; list endpoints use cursor pagination; creating POSTs accept `Idempotency-Key`.

## Endpoints

- GET /admin/v1/platform/stats/timeseries · GET /admin/v1/organizations/{id}/stats (the basic platform counts are served by module 002 at /admin/v1/platform/stats)
- GET /admin/v1/organizations/{id}/stats/timeseries?metric=&from=&to=
- POST /admin/v1/organizations/{id}/reports/{type} (see 016)

## Integration events published

- `report.completed`

Event envelope (all events): `{ id, type, occurredAt, organizationId, correlationId, actor, data }`; `data` never contains secrets or PII beyond ids (Constitution IV).
