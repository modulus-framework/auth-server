# Web brief: Identity Console and Account Portal

For the **web agent** (for example Codex). Read `AGENTS.md` first. Scope is specs **017 (Identity Console)** and **018 (Account Portal)** only. Everything here is derived from those specs, ADR-007, the OpenAPI contracts and the security baseline; where this brief is silent, ask before inventing.

## Where it stands (2026-12-24)
- **Console** (`console/`): screens, all against the real BFF: dashboard, organizations and their settings, users, applications, roles, a user's sessions (on the users screen), sign out everyone (settings), keys, audit (with a security events tab), notifications, platform administrators, safeguards (legal hold, owner recovery), system client secrets, units, groups, settings, identity providers (with claim mappers; a user's linked accounts on the users screen), resources, and scopes (consent flag and claim mappings; these two have unit tests only). The others are checked in Chromium by `compose-console-check.py --browser` (direct, and behind Nginx); the HTTP check also runs behind HAProxy. Not built, so not in the UI: dashboard statistics, devices and device-lock policy, webhooks and reports (spec 017 lists them).
- **Console layout**: a top bar naming the organization, a grouped sidebar, and per screen a list, a separate create page and a detail page (tabbed where there is more than one subject). `console/src` is `app/` (shell wiring, routes, session), `layout/`, `ui/` (shared pieces), `lib/`, `features/<screen>/` and `styles/`. The Console has its own styles; `shared/src/theme.css` styles the Account Portal only. A new screen uses `ui/PageHeader` and `ui/Tabs`.
- **Account Portal** (`account/`): all ten R1 sections have screens and a backend: profile, password, devices, two-step verification, sessions, consents, login history, linked accounts, data export and account deletion. The backend check (`compose-account-check.py`) covers the password change and `compose-account-device-check.py` drives the devices screen in Chromium; the other screens are covered by unit tests only, not by a browser run.
- **Shared** (`shared/`): the API client is generated from the contracts with `npm run generate:api` in `shared`. Regenerate after any contract change. The CI job `web` runs the tests, type checks and builds, but not a check that the generated code is current.
- Code that copies a `Request` must use `rebuildRequest` from `@synvro/shared/api` (see `NOTES.md`, 2026-11-26).
- The text below is the original brief. Its rules still apply; where it describes the backend or a screen as unbuilt, it is out of date. The status above is the current one.

## What you are building
Two static single-page apps, plus a shared package:

| Path | What | Served at | Spec |
|---|---|---|---|
| `web/console` | Admin app (React + TypeScript + Vite) | `/console/` on the Platform Organization host | `specs/017-identity-console/` |
| `web/account` | End-user self-service app | `/account/` on **each organization host** | `specs/018-account-portal/` |
| `web/shared` | Generated API client, UI primitives, i18n catalogs, problem-details handling | imported by both | FR-CON-005/006 |

Not yours: the **server-rendered login, consent, recovery and enrollment pages** (spec 009), the **BFF** itself (backend, `Synvro.Host.Web`) and anything under `src/`. They are pending spike S4 (`docs/architecture/spikes/S4-plan.md`).

## Stack and standards
- React, TypeScript (strict), Vite. **Radix UI** primitives + **Tailwind CSS** (design tokens). A headless table library (**TanStack Table** over semantic `<table>`) for large lists, with a plain paginated table as the fallback if its accessibility test fails (spec 017 section 9). These choices are **approved by the owner** (2026-11-21) and have inventory rows with their declared licences. Before first use still lock the exact version in `package-lock.json` and re-check its licence text; transitive dependencies must also pass the allow-list (run a licence scanner in web CI; the NuGet licence gate does not cover npm).
- **WCAG 2.2 AA** (NFR-A11Y-001): keyboard operable, visible focus, labelled controls, correct roles, no colour-only meaning. Test with axe-core and Playwright.
- **i18n-ready** (NFR-I18N-001): English only at R1, but no hard-coded user-facing strings, message catalogs, RTL-ready layout (CSS logical properties).
- Package manager lockfile committed; no `postinstall` scripts from untrusted packages; every npm package needs an inventory row first.

## Security rules (non-negotiable)
- **No token ever reaches JavaScript.** The BFF keeps tokens server-side and sets a `__Host-` session cookie. Do not read, store or log access/refresh/ID tokens; do not use `localStorage`/`sessionStorage`/IndexedDB for anything sensitive.
- **Antiforgery on every state-changing call** (POST, PUT, PATCH, DELETE): the BFF returns a token from `GET /bff/user` (`csrfToken`); send it in the **`X-CSRF-Token`** header (decided; see `docs/architecture/security-baseline.md` and `specs/017-identity-console/spec.md`). A missing or wrong token returns `403` with code `csrf.invalid`; the token changes at login and on privilege changes, so refetch `GET /bff/user` after either. Keep it in memory only. Cookies are `SameSite`; never send credentials cross-origin.
- **No inline script or style, no `eval`, no third-party scripts.** The app must run under a strict nonce/`self` CSP. Build output must not require `unsafe-inline`.
- Escape everything; never render server strings with `dangerouslySetInnerHTML`. Never put a secret, a recovery code or a key in the UI after its one-time display, and never in logs, analytics or error reports.
- Organization context is explicit: the Console always shows which organization is administered (banner, FR-CON-003). **Never send `organizationId` in a request body**; organization-scoped calls use the path (`/admin/v1/organizations/{organizationId}/...`). Foreign ids return 404; treat 404 as "not found", never as a hint.

## API contract
- The only source of truth is `specs/*/contracts/openapi.yaml` and `docs/architecture/api/openapi-common.yaml`. **Generate the client; do not hand-write request or response types** (FR-CON-006). Suggested generator: `openapi-typescript` + `openapi-fetch` (both MIT, owner-approved), with a script `web/shared` `npm run generate:api` that reads the contracts and fails CI if the generated code is out of date.
- JSON for admin and account APIs is **camelCase**. OAuth wire formats (`/connect/*`) are snake_case but the SPAs do not call them directly.
- **Errors**: every failure is `application/problem+json` with `code`, `traceId`, `correlationId` and, for validation, `errors[{field, code, message}]`. Map `code` to localised messages; show `correlationId` in the error boundary so users can quote it. Handle at least: `auth.unauthenticated` (redirect to `/bff/login`), `auth.step_up_required` (run re-authentication, then retry), `authz.denied` (hide/disable and explain), `csrf.invalid` (refetch `/bff/user` for a new token and retry once), `concurrency.stale` (412: conflict UI that shows the newer version), `rate_limit.exceeded` (429 with `Retry-After`), `validation.failed` (field errors), `platform.maintenance` and `service.unavailable` (503).
- **Pagination**: cursor-based (`limit`, `cursor`, response `nextCursor`). **Concurrency**: send `If-Match` with the `ETag` on updates. **Idempotency**: send a fresh `Idempotency-Key` (UUID) on creating POSTs and reuse it on retry.
- Operations declare `x-required-permission` and `x-step-up` (`max_age_seconds`): use them to drive UI behaviour, but **the server stays the sole authority** (FR-CON-002).

## BFF endpoints (both apps)
`GET /bff/login?returnTo=` · `GET /bff/callback` · `GET /bff/logout` · `GET /bff/user` (`{authenticated, displayName, organization, csrfToken}`; `organization` is the id, and permissions come from `/bff/api/me/capabilities`) · `/bff/api/*` proxies to `/admin/v1/*` (Console) or `/account/v1/*` (Account Portal). The SPA only ever talks to `/bff/*` on its own origin. Contract: `specs/017-identity-console/contracts/openapi.yaml`, `specs/018-account-portal/contracts/openapi.yaml`.

## Console (017)
- **Routes and menus come from `GET /admin/v1/me/capabilities`** (spec 013 contract). A route the caller cannot use does not exist in the UI.
- **Screens (R1, FR-CON-004)** and the API tag that feeds each: dashboard (platform/organization stats: 002, 020), organizations and organization settings (001), users (004), units and groups (005), applications, scopes and resources (008), roles, permissions and policies (013), identity providers (014), sessions, **devices and device-lock policy** (011), keys (006), security events and audit (015), notifications and templates (003), platform settings, administrators, break-glass and health (002), webhooks and reports (016), authentication policy (only when 106 ships).
- **Destructive actions** (delete organization, revoke key, delete user, rotate or reveal secrets, enforce device lock) need **typed confirmation** and **step-up** (`x-step-up`), and show the reason field the API requires.
- **Secrets shown once** (client secrets, webhook secrets, enrollment codes): display once with a copy button, warn clearly, clear from memory on leaving the dialog.
- **Device lock** (ADR-019): the `enforce` change has a self-lockout guard on the server; surface its error, offer `monitor` first, and link to the rollout runbook `docs/operations/runbooks/device-lock-rollout-and-recovery.md`.

## Account Portal (018)
Sections (FR-ACC-001): profile, password, MFA (TOTP, recovery codes), sessions, **my devices** (list, request enrollment, approve from an Approved device, revoke), consents, login history, linked accounts, data export, account deletion request. Passkeys, phone OTP and push sections appear only when specs 100, 104, 105 ship. Sensitive actions require recent authentication (`max_age`), handled through the step-up flow. **Browser device keys** (WebCrypto non-extractable keys for device lock) are produced by the *auth pages* (009), not by this SPA, except where spec 011/ADR-019 says the portal proves possession to approve a device: do not implement that without the backend agent's contract.

## Working without the backend
The backend is being built in parallel. Develop against **mock responses generated from the contracts** (MSW, MIT, owner-approved), keep fixtures under `web/shared/mocks`, and cover every error `code` above. When the real API lands, run the same tests against it; a mismatch is a contract bug to report, not something to patch around in the UI.

## Commands
In `web/`: `npm ci`, then `npm run test -w <shared|console|account>`, `npm run typecheck -w <...>`, `npm run build -w console`. Against the real server in a browser: `scripts/compose-console-check.py --browser` (see `deploy/compose/README.md`).

## Local development
Dev hostnames are `*.auth.localhost` (`acme.auth.localhost`, platform organization `auth.localhost`), see `docs/operations/deployment.md`. Use HTTPS locally (`mkcert`) so `__Host-` cookies and secure-context APIs behave as in production. Never point the apps at a production host.

## Tests and quality gates
- Unit and component tests tagged with the spec ids (`FR-CON-…`, `FR-ACC-…`, `AS-CON-…`, `AS-ACC-…`), written **before** the implementation.
- **Playwright** end-to-end for core flows and **axe-core** on every screen. A11y violations fail the build.
- Lint and type-check clean; the generated client is up to date; no new dependency without an inventory row; bundle free of inline scripts.
- Acceptance scenarios to automate first: `specs/017-identity-console/spec.md` (AS-CON-01…) and `specs/018-account-portal/spec.md` (AS-ACC-01…).

## Reporting problems and gaps
Do not edit specs or contracts yourself. Write findings in `web/NOTES.md` as: *what the UI needs*, *which spec/contract is silent or wrong* (file and line), *proposal*. The backend agent or the owner resolves them. Anything the spec does not define is a `[NEEDS CLARIFICATION]`, not a guess.

## Suggested order of work
1. `web/shared`: project setup, API client generation script, problem-details handling, i18n scaffold, mock layer.
2. `web/console` shell: BFF session (`/bff/user`), capability-driven routing, organization banner, error boundary with correlation id, step-up handling.
3. Console screens in the order of the backend milestones (roadmap M1 organizations/platform, M2 users, M3 applications and keys, M4 sessions/devices, M5 roles/policies/orgs, M6 IdPs, M7 the rest).
4. `web/account` shell and sections in the order: sessions, devices, password/MFA, consents, linked accounts, data export/deletion.
5. Accessibility audit and Playwright suites before each milestone exit.
