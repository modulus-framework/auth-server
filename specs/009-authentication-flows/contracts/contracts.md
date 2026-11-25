# Contracts: Authentication flows and Auth Portal

> Contract-first (Constitution VII): these endpoints and events are the review surface. Detailed request/response schemas live in [`openapi.yaml`](openapi.yaml) in this folder (shared components in `docs/architecture/api/openapi-common.yaml`), diffed in CI. Errors are RFC 9457 problem details with stable codes; list endpoints use cursor pagination; creating POSTs accept `Idempotency-Key`.

## Endpoints

- GET|POST /auth/login · /auth/mfa · /auth/consent · /auth/logout (HTML, antiforgery)
- GET|POST /auth/register · /auth/forgot-password · /auth/reset-password · /auth/verify-email
- POST /auth/reauthenticate (step-up)
- GET /auth/device/challenge · POST /auth/device/proof · POST /auth/device/enrollment-request (device lock; delegates to 011 `IDeviceGate` and `IDeviceEnrollment`)
- Back-channel logout delivery (outbound, signed logout_token)

## Extension seams (in 009 Contracts; implemented by other modules, never called by name)

- Authentication methods come from 010's `IAuthenticatorRegistry` (the `IAuthenticator` contract is owned by 010, FR-MFA-008); 009 orders steps by capability and never references a method
- `IExternalLoginProvider` (alias, display name, start URL): implemented by 014 so 009 can render IdP buttons without referencing 014
- `ILoginCompletion`: used by 014 to hand a verified external identity to the 009 login pipeline

## Integration events published

- `auth.login_succeeded|failed`
- `auth.logout`
- `auth.step_up_completed`
- `auth.new_device_login`

Event envelope (all events): `{ id, type, occurredAt, organizationId, correlationId, actor, data }`; `data` never contains secrets or PII beyond ids (Constitution IV).
