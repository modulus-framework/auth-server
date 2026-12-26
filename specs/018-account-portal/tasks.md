# Tasks: Account Portal

**Spec**: `spec.md` · **Plan**: `plan.md` · **Regenerated** 2026-11-20 from the accepted spec and plan; re-validate with `/speckit.tasks` if the spec changes. Conventions: `docs/quality/spec-conventions.md` (test before implementation, `[P]` = parallel-safe, each task keeps the build green).

## Phase 1 — Setup
- [x] T001 Create the `web/account` React + TypeScript + Vite project and its BFF endpoint group in `Synvro.Host.Web` (no module .NET projects; boundary per ADR-007). *Done-check:* `dotnet build`, `dotnet test tests/Architecture.Tests` and the SPA build pass.
- [x] T002 [P] Generate the typed API client in `web/shared` from the account OpenAPI. *Done-check:* build and client regeneration is deterministic in CI.
- [~] T003 [P] Test: AS-ACC-01 `[FR-ACC-001]`. *Done-check:* tests exist, tagged `FR=FR-ACC-001`, and fail for the right reason
- [~] T004 Implement `FR-ACC-001`: Profile view/edit, change password, MFA management, sessions list/revoke, consents list/revoke, login histo... *Done-check:* `dotnet test --filter "FR=FR-ACC-001"` green
- [x] T005 [P] Test: AS-ACC-02 `[FR-ACC-002]`. *Done-check:* tests exist, tagged `FR=FR-ACC-002`, and fail for the right reason
- [~] T006 Implement `FR-ACC-002`: Same BFF and CSP posture as the Console, served on the organization host under `/account`. Sensitive actions requi... *Done-check:* `dotnet test --filter "FR=FR-ACC-002"` green

## Final phase — Hardening and checkpoint
- [ ] T007 OpenAPI for this module complete in `contracts/openapi.yaml`; contract tests and breaking-change diff green
- [ ] T008 Extend redaction canary corpus; verify audit and metrics for every privileged command
- [ ] T009 Run `quickstart.md` end to end on a clean Compose stack (checkpoint)
- [ ] T010 Update `docs/requirements/traceability.csv` status to verified and the dependency inventory

## Slice (2026-12-02): the portal's backend, shell and password screen (proposal `proposal-account-bff.md`, accepted D1 to D9)
- [x] T-ACC1 One BFF (`src/Bff`) with a Console and an Account **profile** (cookie, paths, API target, scopes, client lookup); the Console's 59 BFF tests pass unchanged. Migration `bff 0004_profile.sql`; the sealed session is also bound to its profile.
- [x] T-ACC2 The account profile: `/account/bff/login`, `/account/callback`, `/account/bff/user`, `/account/bff/logout`, `/account/bff/api/*` to `/account/v1/*`. Off unless `AccountPortal:Enabled`. Reads each organization's portal client from OpenBao (`VaultAccountPortalClients`). `AccountBffTests` (12) and `BffSessionStoreTests`.
- [x] T-ACC3 Serves `web/account` under `/account/` with the Console's policy, on organization hosts only; the callback, BFF and API paths stay with the backend.
- [x] T-ACC4 The shell and the password screen (`web/account`, 15 tests), on the generated client through `/account/bff/api`. Other sections say they are not available: they have no API.
- [x] T-ACC5 `scripts/compose-account-check.py` (with `compose.console.yaml` and `compose.account.yaml`) passed on rootless Podman on 2026-12-02; it is a CI step.
- [x] T-ACC6 Documents: `deployment.md`, the Compose README, status, gaps.
**Found by building it, all fixed:** the portal client was registered without the port the backend uses (`AccountPortalOptions`); the web role could not read the portal secret (policy now grants `read`, owner decision 2026-12-02); a password change revoked the access and ID token of the session it was made from, so the portal was signed out and could not sign out (spec 004 says that session stays).
- [x] T-ACC7 (2026-12-02) Sessions section: `GET/DELETE /account/v1/sessions`, `POST :revoke-all` (spec 011 FR-SES-003, tasks T010/T011 first slice), `SessionsScreen` (4 tests), steps in the Compose check. Lists live sessions of the person, marks the current one; the current one cannot be ended there (422 `session.current`, **proposed, not confirmed by the owner**). No device, browser or location: no user agent or address is stored (spec 011 data model has `ip`, `ua_summary`; not built).
- [x] T-ACC8 (2026-12-02) Authenticator section: `/account/v1/mfa` (status, `totp:begin`, `totp:activate`, `totp`, `recovery-codes:regenerate`; spec 010), `MfaScreen` (5 tests). Changing or removing needs a session that passed the second step (403 `account.second_step_required`). The contract's `confirmTotp` stays 204 (a 200 would be a breaking change), so recovery codes come from the new `activateTotp`. Proposed, not confirmed (see `contract-changes.md`).
- [x] T-ACC9 (2026-12-02) Profile section: `GET`/`PATCH /account/v1/profile` (spec 004), `ProfileScreen` (3 tests). Name, language and time zone only; username and email are shown; any other field is 422 `user.field_unsupported` (**proposed**: the spec does not say what a person may edit). Audited as the person; the host now sets the request actor for an account caller (`UseBearerActor`), checked in the Compose run, because the test host has its own actor.
- [x] T-ACC10 (2026-12-02) Sign-in history: `GET /account/v1/login-history` (spec 015), `LoginHistoryScreen` (2 tests). The person's own `user.sign_in` records, 50 at most, no cursor; no address or device (**privacy decision open**).
- [x] T-ACC11 (2026-12-02) Consents section: `GET`/`DELETE /account/v1/consents` (spec 012 first slice), `ConsentsScreen` (3 tests). The list is empty in practice until the consent screen of the authorization flow records grants (spec 012 tasks).
- [x] T-ACC12 (2026-12-03) `compose-account-check.py` also covers sign-in history and consents (list, antiforgery, revoke own only, audit); passed on rootless Podman. The consents are seeded with SQL.
- [x] T-ACC13 (2026-12-14) Data export and Delete account sections: `DataExportScreen` (prepare, then download) and `DeletionScreen` (password, code, confirmation; pending date and cancel), 9 tests (spec 004 FR-USR-009). Not yet walked in a browser with axe.
- [x] T-ACC12 (2026-12-26) Devices section: `DevicesScreen` over `GET/DELETE /account/v1/devices` and the approval routes (spec 011 FR-SES-009, FR-SES-010); unit tests and `compose-account-device-check.py` in Chromium. Registering stays at sign-in (no "request enrollment" button).

**Not built, and why:** consents recording (the authorization flow's consent screen), linked accounts (spec 014 has none), Each is a module build-out of its own, not a portal slice.
**Open:** D7 (`max_age` for the password screen) is **not built**; the password change asks for the current password anyway. The other nine sections of FR-ACC-001 need `/account/v1` APIs (profile, MFA, sessions, devices, consents, login history, linked accounts, export, deletion) that are not specified in detail; consent (012) and federation (014) are not built. The browser run (Chromium) and axe were not done for the portal; the screens are unstyled. No portal secret rotation (G-07). The portal client of an organization created before this has no port in its redirect address (works on 443 only). Localization: English only.

**Styling (2026-12-03):** the portal uses the theme shared with the Console (`web/shared/src/theme.css`); not run with axe or in a browser on the real stack.
