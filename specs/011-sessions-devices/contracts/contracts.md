# Contracts: Sessions and devices

> Contract-first (Constitution VII): these endpoints and events are the review surface. Detailed request/response schemas live in [`openapi.yaml`](openapi.yaml) in this folder (shared components in `docs/architecture/api/openapi-common.yaml`), diffed in CI. Errors are RFC 9457 problem details with stable codes; list endpoints use cursor pagination; creating POSTs accept `Idempotency-Key`.

## Endpoints

- GET /account/v1/sessions · DELETE /account/v1/sessions/{id} · POST /account/v1/sessions:revoke-all
- GET /admin/v1/organizations/{id}/users/{uid}/sessions · DELETE …/sessions/{sid} · POST …/sessions:revoke-all
- GET|PUT /admin/v1/organizations/{id}/session-policy
- GET|PUT /admin/v1/organizations/{id}/device-policy (organization default; step-up for `enforce`)
- PUT|DELETE /admin/v1/organizations/{id}/device-policy/overrides/{scopeType}/{scopeId} (unit|group|application|user; tighten only)
- GET /admin/v1/organizations/{id}/users/{uid}/devices · POST …/devices/{did}:approve|:reject|:suspend|:reinstate|:revoke
- POST /admin/v1/organizations/{id}/users/{uid}/device-enrollment-codes (shown once)
- GET /admin/v1/organizations/{id}/reports/device-readiness (users with no `Approved` device; monitor mode)
- GET /account/v1/devices · DELETE /account/v1/devices/{id}
- POST /account/v1/devices/{did}:approve (existing-device approval, requires proof from an `Approved` device)

## Device gate contracts consumed by 009 and 007

- `IDeviceGate.IssueChallenge(organization)`: single-use, short-lived server challenge.
- `IDeviceGate.Evaluate(organization, user, app, proof?)` → `Allowed(deviceId)` | `EnrollmentRequired` | `Denied(reason)`; fails closed; reads PostgreSQL when Valkey is unavailable.
- `IDeviceEnrollment.Request(organization, user, publicKey, label, proofOfPossession)` → `Pending` registration.
- 009 calls the gate as a pipeline step after primary credentials and MFA (FR-AUT-009); 007 re-checks the bound `device_id` at refresh, introspection and userinfo (FR-OID-007).

As built (2026-12-26, in `Synvro.Modules.Sessions.Contracts`): `IDeviceGate` is `BeginAsync` (after primary credentials and MFA; a token when policy asks for the step), `PageAsync` (fresh challenges) and `AnswerAsync` (the verdict), with organization scope only, so it takes no application. `IDeviceEnrollment` is `ChallengeAsync` and `RequestAsync`. Module 007 does not call a device contract: the session check of module 011 applies policy and device state.

## Read/registration contracts consumed by 007 (007 depends on 011, never the reverse)

- `ISessionReader` (is session active, idle/absolute expiry)
- `ISessionClientRegistrar` (attach client to session at token issuance)
- Revocation propagation is event-driven: 007 consumes `session.revoked` (at-least-once, idempotent) and also checks `ISessionReader` at every token use (FR-OID-007), so there is no staleness window.

## Integration events published

- `session.created`
- `session.revoked`
- `session.expired`
- `session.unusual_detected`
- `device.enrollment_requested|approved|rejected|suspended|reinstated|revoked|expired`
- `device.access_denied` (with `enforced` flag)
- `device.policy_changed`

Event envelope (all events): `{ id, type, occurredAt, organizationId, correlationId, actor, data }`; `data` never contains secrets or PII beyond ids (Constitution IV).
