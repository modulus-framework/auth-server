# Feature Specification: Identity Console (React)

**Spec ID**: `017-identity-console`  
**Release**: R1  
**Status**: Accepted, implementation-ready (spike S4 passed 2026-11-21; ADR-007 Accepted)  
**BRS sources**: §8.1, SEC-004/008/009, NFR-A11Y-001  
**Depends on**: 016  
**Last updated**: 2026-11-20

> Behaviour and constraints only; implementation lives in `plan.md`. Terms follow `docs/requirements/glossary.md`; state names follow `docs/architecture/state-machines.md`.

## 1. Purpose and boundary
Administrative web application for platform, organization and unit administrators, served as static assets behind a backend-for-frontend that holds the OIDC session.

- **Owns:** (none; static SPA + BFF)
- **Does not own:** anything assigned to another module in `docs/architecture/modules-and-boundaries.md`.

## 2. User stories
### US1 — Administer an organization in the browser (P0)
As an organization administrator, I want a console showing only what I may do so that administration is safe and efficient.
**Independent test:** demonstrable on its own via `quickstart.md` step 1.

### US2 — Never lose context (P0)
As an administrator of many organizations, I want a clear organization context banner so that I never change the wrong organization.
**Independent test:** demonstrable on its own via `quickstart.md` step 2.

## 3. Functional requirements
Format: `FR-id` — requirement `⇢ BRS reference`.

- **FR-CON-001** The Console is a static SPA behind a BFF: it holds no tokens, uses the `__Host-` session cookie, and has antiforgery on mutating calls: the token from `GET /bff/user` is sent in the `X-CSRF-Token` header and a missing or wrong token returns 403 `csrf.invalid`. ⇢ ADR-007, SEC-004/008
- **FR-CON-001 (hosts)** *(architect decision, 2026-11-25, delegated by the owner; gap G-23)* The Console is served on the Platform Organization's host and, over https, on the registered hostname of every other `Active` organization. On each host it signs people in at that organization with that organization's admin sign-in client and secret. The origin it trusts is built from the installation's Console address (scheme and port) and the organization's registered hostname, never from request headers. A session works only on the host that created it.
- **FR-CON-002** Navigation per §8.1, but **menu items and routes are generated from the effective permission set** returned by `/admin/v1/me/capabilities`. The server remains the sole authority. ⇢ §8.1
- **FR-CON-003** *(Not needed for Release 1: owner, 2027-01-02. Each organization is administered on its own host, so there is nothing to switch between.)* Organization switcher with explicit context banner, so every screen shows which organization is being administered. ⇢ AB-03
- **FR-CON-004** Screens (R1): dashboard, organizations, organization settings, users, units, groups, applications, scopes, roles/permissions, policies, authentication policy (when 106 ships), IdPs, sessions, devices and device lock policy, keys, security events, audit, notifications, platform settings, health. Destructive operations require typed confirmation and step-up. ⇢ §8.1
- **FR-CON-004 (organization settings screen)** *(architect decision, 2026-11-26, delegated by the owner)* The screen offers only settings the product enforces: `password.minLength` (12 to 128; the server may require more), `password.historyCount` (5 to 24; 5 is shown when none is stored; added 2026-11-29), `mfa.required`, `registration.selfRegistration` (not offered for the Platform Organization, where it is never in effect) and `registration.invitationLifetimeDays`. A stored value that nothing enforces is not offered, so the screen never presents a rule that does not apply. Saving replaces the document with the ETag that was read and returns every value the screen does not offer exactly as it was read. Without `organization.settings.update` the screen is read-only.
- **FR-CON-005** UX standards: Radix primitives + Tailwind tokens, keyboard-accessible, WCAG 2.2 AA, i18n-ready, error boundary with correlation id display, optimistic concurrency conflict UI. ⇢ NFR-A11Y-001
- **FR-CON-006** API client generated from OpenAPI (no hand-written fetch types). Playwright e2e suite for core flows. ⇢ §6.5

## 4. Acceptance scenarios (Given / When / Then)
Every FR is referenced by at least one scenario (enforced by `scripts/check-spec-completeness.ps1`). Each becomes an automated test, tagged with its FR id, before implementation (Constitution VI).

- AS-CON-01 [FR-CON-001] Given the Console running, when browser storage and network are inspected, then no access or refresh token is present; the session is a __Host- HttpOnly cookie; mutating calls without the `X-CSRF-Token` header, or with another session's token, fail with 403 `csrf.invalid`.
- AS-CON-02 [FR-CON-002] Given a security administrator and an application administrator, when each opens the Console, then menus match the capabilities endpoint and direct URL access to a forbidden area shows 403 from the API.
- AS-CON-03 [FR-CON-003] Given two organizations, when switching, then the banner, URLs and cached data change and no data from the previous organization remains.
- AS-CON-04 [FR-CON-004] Given a delete-organization or revoke-key action, when started, then typed confirmation and step-up are required and the action is audited with the reason.
- AS-CON-05 [FR-CON-005] Given the Console, when scanned with axe-core and navigated by keyboard only, then there are no AA violations and all primary tasks are possible.
- AS-CON-06 [FR-CON-005] Given a concurrent edit conflict, when saving, then a conflict dialog shows the correlation id and lets the admin reload or merge.
- AS-CON-07 [FR-CON-006] Given the generated API client, when the OpenAPI changes, then the TypeScript build fails on incompatible usage; the Playwright suite covers login, create organization, create user, create app, revoke session.
- AS-CON-08 [FR-CON-001] Given a signed-in Console, when the administrator signs in again or their privileges change, then `csrfToken` changes and a request using the previous token is rejected with 403 `csrf.invalid`.
- AS-CON-09 [FR-CON-001] Given two organizations, when someone opens the Console on a tenant's host, then they sign in at that organization with its own client and secret and administer only it; the session cookie or token of one organization is refused on another's host, and with an http Console address a tenant host serves no Console.
- AS-CON-10 [FR-CON-002] Given a tenant administrator, when the Console opens, then screens that only the platform may use (dashboard, organizations) are not offered and cannot be opened by address, and the first permitted screen is shown; with no permitted screen it says that this account has no administrative access.
- AS-CON-11 [FR-CON-004] Given an administrator who may read settings, when they open organization settings and save a change, then only enforced settings are offered, the request carries the ETag that was read, and all other stored values are unchanged; without the update permission nothing can be edited or saved, and on the Platform Organization self-registration is not offered.

## 5. Non-functional requirements
Applicable (see `docs/requirements/nfr-catalogue.md`): NFR-SEC-001, NFR-SEC-003, NFR-SEC-004, NFR-OBS-001, NFR-MAINT-001, NFR-A11Y-001, NFR-I18N-001.

## 6. Security and abuse cases
| Abuse case | Description | Primary controls |
|---|---|---|
| AB-03 | IDOR across organizations through admin API IDs | Organization in path, L2/L4 isolation, 404 not 403 for foreign ids |
| AB-12 | Stored XSS via tenant branding/templates/profile fields | Sandboxed templates, sanitizer, strict CSP, no tenant JS |
| AB-14 | Privilege escalation in admin plane (role self-grant, organization-admin to platform) | Fixed catalogue, grant-ceiling rule (cannot grant more than you hold), built-in roles immutable, step-up |
| AB-18 | Session fixation / CSRF on session endpoints | Session id rotation on auth, antiforgery, `SameSite`, origin checks |

## 7. Edge cases and design notes
- See scenarios above; add edge cases found during clarification.

## 8. Out of scope
- Capabilities assigned to other modules, and R2/R3 items listed in `docs/requirements/release-roadmap.md`.

## 9. Open questions
- Component set: **Radix primitives + Tailwind** confirmed. Data grid: a headless table library (**TanStack Table**, owner-approved 2026-11-21) over semantic `<table>` markup with keyboard and screen-reader support; its accessibility is verified in the S4 supporting check, with a plain paginated table as the fallback *(decided by owner delegation 2026-11-20)*.
## 10. BRS coverage
| FR | BRS reference |
|---|---|
| FR-CON-001 | ADR-007, SEC-004/008 |
| FR-CON-002 | §8.1 |
| FR-CON-003 | AB-03 |
| FR-CON-004 | §8.1 |
| FR-CON-005 | NFR-A11Y-001 |
| FR-CON-006 | §6.5 |
