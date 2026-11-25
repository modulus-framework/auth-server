# Contracts: OIDC / OAuth 2.0 protocol layer

> Contract-first (Constitution VII): these endpoints and events are the review surface. Detailed request/response schemas live in [`openapi.yaml`](openapi.yaml) in this folder (shared components in `docs/architecture/api/openapi-common.yaml`), diffed in CI. Errors are RFC 9457 problem details with stable codes; list endpoints use cursor pagination; creating POSTs accept `Idempotency-Key`.

## Endpoints

- GET /.well-known/openid-configuration (per organization host)
- GET /connect/authorize
- POST /connect/token
- GET|POST /connect/userinfo
- GET|POST /connect/logout
- POST /connect/revocation
- POST /connect/introspect
- POST /connect/device · /connect/verification (R1.1)
- GET /connect/jwks (alias of keys module)

## Integration events published

- `token.issued (ids only)`
- `token.revoked`
- `refresh_token.reuse_detected`
- `authorization.revoked`

Event envelope (all events): `{ id, type, occurredAt, organizationId, correlationId, actor, data }`; `data` never contains secrets or PII beyond ids (Constitution IV).
