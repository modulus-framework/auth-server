# Contracts: MFA / TOTP and recovery codes

> Contract-first (Constitution VII): these endpoints and events are the review surface. Detailed request/response schemas live in [`openapi.yaml`](openapi.yaml) in this folder (shared components in `docs/architecture/api/openapi-common.yaml`), diffed in CI. Errors are RFC 9457 problem details with stable codes; list endpoints use cursor pagination; creating POSTs accept `Idempotency-Key`.

## Endpoints

- POST /account/v1/mfa/totp:begin · POST …/totp:confirm · DELETE …/totp
- POST /account/v1/mfa/recovery-codes:regenerate
- POST /auth/mfa (challenge, HTML)
- POST /admin/v1/organizations/{id}/users/{uid}/mfa:reset (step-up)
- GET|PUT /admin/v1/organizations/{id}/mfa-policy
- GET /admin/v1/organizations/{id}/users/{uid}/mfa-history

## Authenticator contract (owned by 010; consumed by 009 and implemented by 100, 104, 105)

- `IAuthenticator` with its capability descriptor: `method_id`, factor type, roles (`primary` | `secondary` | `recovery`), ceremonies (enroll, verify, remove, rename), assurance properties (`phishing_resistant`, `device_bound`, `user_verification`, `restricted`), emitted `amr` values, rate-limit and audit hooks.
- `IAuthenticatorRegistry`: lists the methods available to a user and organization by capability; used by 009 to build the step pipeline.
- Later methods depend on 010 Contracts only; 009 does not reference them.

## Integration events published

- `mfa.enrolled|removed|reset`
- `mfa.challenge_failed`
- `mfa.locked` — `{ userId }`; published when the second step's temporary lock starts
- `recovery_code.used`
- `trusted_browser.issued|revoked`

Event envelope (all events): `{ id, type, occurredAt, organizationId, correlationId, actor, data }`; `data` never contains secrets or PII beyond ids (Constitution IV).
