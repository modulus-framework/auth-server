# Contracts: Consent

> Contract-first (Constitution VII): these endpoints and events are the review surface. Detailed request/response schemas live in [`openapi.yaml`](openapi.yaml) in this folder (shared components in `docs/architecture/api/openapi-common.yaml`), diffed in CI. Errors are RFC 9457 problem details with stable codes; list endpoints use cursor pagination; creating POSTs accept `Idempotency-Key`.

## Endpoints

- GET|POST /auth/consent (HTML)
- GET /account/v1/consents · DELETE /account/v1/consents/{appId}
- GET /admin/v1/organizations/{id}/consents (filters) · DELETE …/consents/{id}
- GET /admin/v1/organizations/{id}/reports/consent

## Integration events published

- `consent.granted`
- `consent.revoked`
- `consent.expired`

Event envelope (all events): `{ id, type, occurredAt, organizationId, correlationId, actor, data }`; `data` never contains secrets or PII beyond ids (Constitution IV).
