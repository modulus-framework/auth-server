# Contracts: Operations

> Contract-first (Constitution VII): these endpoints and events are the review surface. This module has no HTTP API of its own, so no `openapi.yaml`. Errors are RFC 9457 problem details with stable codes; list endpoints use cursor pagination; creating POSTs accept `Idempotency-Key`.

## Endpoints

- (none; scripts, compose files and documents)

## Integration events published

- `(none)`

Event envelope (all events): `{ id, type, occurredAt, organizationId, correlationId, actor, data }`; `data` never contains secrets or PII beyond ids (Constitution IV).
