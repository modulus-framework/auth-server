# Feature Specification: Account Portal

**Spec ID**: `018-account-portal`  
**Release**: R1  
**Status**: Accepted, implementation-ready (spike S4 passed 2026-11-21; ADR-007 Accepted)  
**BRS sources**: §8.3  
**Depends on**: 016, 004, 010, 011, 012, 014  
**Last updated**: 2026-11-20

> Behaviour and constraints only; implementation lives in `plan.md`. Terms follow `docs/requirements/glossary.md`; state names follow `docs/architecture/state-machines.md`.

## 1. Purpose and boundary
End-user self-service web application served on each organization host.

- **Owns:** (none; static SPA + BFF)
- **Does not own:** anything assigned to another module in `docs/architecture/modules-and-boundaries.md`.

## 2. User stories
### US1 — Manage my own account (P0)
As an end user, I want to manage my profile, password, MFA, sessions and consents in one place.
**Independent test:** demonstrable on its own via `quickstart.md` step 1.

### US2 — Privacy rights (P1)
As an end user, I want to export my data and request deletion.
**Independent test:** demonstrable on its own via `quickstart.md` step 2.

## 3. Functional requirements
Format: `FR-id` — requirement `⇢ BRS reference`.

- **FR-ACC-001** Profile view/edit, change password, MFA management, sessions list/revoke, my devices (list, request enrollment, approve from an approved device, revoke), consents list/revoke, login history, linked accounts, data export request, account deletion request. Sections for passkeys and security keys, phone OTP and mobile push appear when 100, 104 and 105 ship. ⇢ §8.3
- **FR-ACC-002** Same BFF and CSP posture as the Console, served on the organization host under `/account`. Sensitive actions require recent authentication (`max_age`). ⇢ §8.3

## 4. Acceptance scenarios (Given / When / Then)
Every FR is referenced by at least one scenario (enforced by `scripts/check-spec-completeness.ps1`). Each becomes an automated test, tagged with its FR id, before implementation (Constitution VI).

- AS-ACC-01 [FR-ACC-001] Given an authenticated user, when using the portal, then profile edit, password change, MFA management, session, device and consent revocation, login history, linked accounts, data export and deletion request all work and show only that user's data.
- AS-ACC-02 [FR-ACC-002] Given a sensitive action and an authentication older than max_age, when attempted, then re-authentication is required; the portal enforces the same cookie, CSP and CSRF posture as the Console (`X-CSRF-Token` required on mutating calls, 403 `csrf.invalid` otherwise) and never shows another organization's data.

## 5. Non-functional requirements
Applicable (see `docs/requirements/nfr-catalogue.md`): NFR-SEC-001, NFR-SEC-003, NFR-SEC-004, NFR-OBS-001, NFR-MAINT-001, NFR-A11Y-001, NFR-I18N-001.

## 6. Security and abuse cases
| Abuse case | Description | Primary controls |
|---|---|---|
| AB-12 | Stored XSS via tenant branding/templates/profile fields | Sandboxed templates, sanitizer, strict CSP, no tenant JS |
| AB-18 | Session fixation / CSRF on session endpoints | Session id rotation on auth, antiforgery, `SameSite`, origin checks |

## 7. Edge cases and design notes
- See scenarios above; add edge cases found during clarification.

### Account Portal client (owner decision, 2026-11-25)
- Redirect URI: exactly `https://{host}/account/callback`, where `{host}` is the organization's registered canonical (primary) hostname. Exact matching; no wildcards.
- Scopes: `openid profile email`. *(Owner, 2026-12-01: also the reserved `account` scope, which only this client gets in a user sign-in; spec 004, FR-USR-003. The platform side is built: the client has the scope and `/account/v1/password:change` accepts its tokens. The Account Portal calls it since 2026-12-02: its password screen, through the BFF.)*
- The client secret is stored in OpenBao only. If storing it fails, no client is created (fail closed).
- The secret is never returned by an API, logged or placed in front-end configuration. Reading it is restricted to authorized platform services.
- Each organization has its own client, isolated from every other organization's.
- The client is managed by the platform (`system_purpose = account-portal`). Organization administrators cannot issue, rotate or revoke its secret through the applications API, or change its name, URIs, grants, scopes or consent setting (409 `application.system_managed`). They can deactivate and reactivate it and require MFA for it: both only restrict access.
- *(2026-12-02, proposal D5)* The portal BFF runs in the web host and reads the secret with the web role, which has `read` on `organizations/+/account-portal-client` for this. Open: platform-driven rotation. Until rotation exists the secret cannot be replaced; the response to a leak is to deactivate the client.

## 8. Out of scope
- Capabilities assigned to other modules, and R2/R3 items listed in `docs/requirements/release-roadmap.md`.

## 9. Open questions
- None open. Spike S4 passed (2026-11-21): the BFF topology is confirmed; the per-organization first-party client is a confidential client created by the organization provisioning saga (spec 001), with its secret stored in OpenBao (ADR-007).

## 10. BRS coverage
| FR | BRS reference |
|---|---|
| FR-ACC-001 | §8.3 |
| FR-ACC-002 | §8.3 |
