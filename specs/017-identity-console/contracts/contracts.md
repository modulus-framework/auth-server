# Contracts: Identity Console (React)

> Contract-first (Constitution VII): these endpoints and events are the review surface. Detailed request/response schemas live in [`openapi.yaml`](openapi.yaml) in this folder (shared components in `docs/architecture/api/openapi-common.yaml`), diffed in CI. Errors are RFC 9457 problem details with stable codes; list endpoints use cursor pagination; creating POSTs accept `Idempotency-Key`.

## Endpoints

- GET /console/* (static)
- GET /bff/login · /bff/callback · /bff/logout · /bff/user
- Proxy /bff/api/* → /admin/v1/* (adds session identity, antiforgery)

## Integration events published

- `(consumes API only)`

Event envelope (all events): `{ id, type, occurredAt, organizationId, correlationId, actor, data }`; `data` never contains secrets or PII beyond ids (Constitution IV).
