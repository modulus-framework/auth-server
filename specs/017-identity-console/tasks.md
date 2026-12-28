# Tasks: Identity Console (React)

**Spec**: `spec.md` · **Plan**: `plan.md` · **Regenerated** 2026-11-20 from the accepted spec and plan; re-validate with `/speckit.tasks` if the spec changes. Conventions: `docs/quality/spec-conventions.md` (test before implementation, `[P]` = parallel-safe, each task keeps the build green).

## Phase 1 — Setup
- [x] T001 Create the `web/console` React + TypeScript + Vite project and the BFF endpoint group in `Synvro.Host.Web` (no module .NET projects; boundary per ADR-007). *Done-check:* `dotnet build`, `dotnet test tests/Architecture.Tests` and the SPA build pass.
- [x] T002 [P] Generate the typed API client in `web/shared` from the admin OpenAPI (016). *Done-check:* build and client regeneration is deterministic in CI.
- [x] T003 [P] Test: AS-CON-01, AS-CON-08 `[FR-CON-001]`. *Done-check:* tests exist, tagged `FR=FR-CON-001`, and fail for the right reason
- [x] T004 Implement `FR-CON-001`: The Console is a static SPA behind a BFF: it holds no tokens, uses the `__Host-` session cookie, and has an... *Done-check:* `dotnet test --filter "FR=FR-CON-001"` green
- [~] T005 [P] Test: AS-CON-02 `[FR-CON-002]`. *Done-check:* tests exist, tagged `FR=FR-CON-002`, and fail for the right reason *(2026-12-28: AS-CON-02 has no tagged test)*
- [x] T006 Implement `FR-CON-002`: Navigation per §8.1, but **menu items and routes are generated from the effective permission set** returned... *Done-check:* `dotnet test --filter "FR=FR-CON-002"` green
- [ ] T007 [P] Test: AS-CON-03 `[FR-CON-003]`. *Done-check:* tests exist, tagged `FR=FR-CON-003`, and fail for the right reason
- [ ] T008 Implement `FR-CON-003`: Organization switcher with explicit context banner, so every screen shows which organization is being administered. *Done-check:* `dotnet test --filter "FR=FR-CON-003"` green
- [~] T009 [P] Test: AS-CON-04 `[FR-CON-004]`. *Done-check:* tests exist, tagged `FR=FR-CON-004`, and fail for the right reason *(2026-12-28: no screens for scopes, policies, device or consent administration, platform settings, health)*
- [~] T010 Implement `FR-CON-004`: Screens (R1): dashboard, organizations, organization settings, users, units, groups, applications, scopes, roles/permissio... *Done-check:* `dotnet test --filter "FR=FR-CON-004"` green *(2026-12-28: no screens for scopes, policies, device or consent administration, platform settings, health)*
- [~] T011 [P] Test: AS-CON-05, AS-CON-06 `[FR-CON-005]`. *Done-check:* tests exist, tagged `FR=FR-CON-005`, and fail for the right reason *(2026-12-28: English only)*
- [~] T012 Implement `FR-CON-005`: UX standards: Radix primitives + Tailwind tokens, keyboard-accessible, WCAG 2.2 AA, i18n-ready, error bound... *Done-check:* `dotnet test --filter "FR=FR-CON-005"` green *(2026-12-28: English only)*
- [~] T013 [P] Test: AS-CON-07 `[FR-CON-006]`. *Done-check:* tests exist, tagged `FR=FR-CON-006`, and fail for the right reason *(2026-12-28: the browser suite does not cover every flow of AS-CON-07)*
- [~] T014 Implement `FR-CON-006`: API client generated from OpenAPI (no hand-written fetch types). Playwright e2e suite for core flows. *Done-check:* `dotnet test --filter "FR=FR-CON-006"` green *(2026-12-28: the browser suite does not cover every flow of AS-CON-07)*

## Final phase — Hardening and checkpoint
- [ ] T015 OpenAPI for this module complete in `contracts/openapi.yaml`; contract tests and breaking-change diff green
- [ ] T016 Extend redaction canary corpus; verify audit and metrics for every privileged command
- [ ] T017 Run `quickstart.md` end to end on a clean Compose stack (checkpoint)
- [ ] T018 Update `docs/requirements/traceability.csv` status to verified and the dependency inventory

**Slice (2026-11-25): backend-for-frontend and first end-to-end run.** `src/Bff/Synvro.Bff` (in the web host when `Console:Enabled`): code flow with PKCE, server-side sessions (`bff.sessions`, RLS, sealed with `Console:SessionKey`), `__Host-` cookie (SameSite=Strict), antiforgery plus Origin and Sec-Fetch-Site checks, proxy `/bff/api/*` to `/admin/v1/*`, Console files with a per-page CSP nonce, Platform Organization host only. Console updated to the real contract; menu lists only the three built screens (dashboard, organizations, users). Tests: `ConsoleBffTests`, `BffSessionStoreTests`, web unit tests, `scripts/compose-console-check.py` (HTTP, and `--browser` with Chromium and axe).
**Open, so no task here is ticked:** the spec's confidential client (the BFF uses the public `synvro-admin-console` with PKCE); refresh tokens (the session ends with the 10 minute access token, then sign-in runs again, silently while the sign-in session lives); RP-initiated logout from elsewhere and back-channel logout do not end BFF sessions early; no rate limit on `/bff/login`; most screens of FR-CON-004; organization switcher (FR-CON-003 shows the platform only); i18n; keyboard-only and screen-reader pass; step-up retry after the redirect is manual.

**Slice (2026-11-25): sign-in security.** Confidential sign-in client with its secret in OpenBao (AS-PLT-21, spec 002); the BFF never signs in without it. Rate limit on `/bff/login` and `/bff/callback`. The BFF ends its session when the API refuses the token; `LoginFlowEndToEndTests` shows that revoking the user's tokens or signing out stops an issued access token at once. This replaces the "public client" and "no rate limit" open items above. **Open:** refresh tokens, back-channel logout to the BFF (the session record stays until the next API call or 10 minutes), secret rotation, shared limit.

**Slice (2026-11-25): tenant hosts (AS-CON-09, AS-CON-10).** The BFF and the Console files are served on each tenant's registered hostname over https, with that tenant's client and secret; the origin comes from configuration and the issuer, never from request headers. The menu offers the platform's screens to platform callers only and a screen cannot be opened by address; an account with no permitted screen is told so. Tests: `ConsoleBffTests`, `nav`, `session` and `tenant-console` web tests, `compose-console-check.py` (HTTP and `--browser`). This replaces "Platform Organization host only" above. **Open:** a tenant has only the users screen; no settings screen (G-25).

**Slice (2026-11-26): organization settings screen (AS-CON-11, AS-CON-06).** The three enforced settings; the other stored values go back unchanged under the ETag that was read; read-only without `organization.settings.update`; no self-registration for the Platform Organization; a concurrent edit opens a dialog (merge or discard) with the error reference. Tests: `settings-screen.test.tsx`, `compose-console-check.py --browser` (a real save and a real conflict). **Fixed:** rebuilt requests passed `Request.body` on as a stream, which is empty in a browser without that property (as Firefox; reproduced by a simulation in `request-body.test.ts`, not in a real Firefox) and which Chromium refuses over HTTP/1.1; they now pass bytes. The Organizations screen now receives the real session refresh for its `csrf.invalid` retry (it had a no-op). This replaces "no settings screen" above. **Open:** the other settings of FR-RLM-005 (G-26); AS-CON-06 on other screens as they gain editing.

**Slice (2026-11-26):** the settings screen offers the minimum password length (12 to 128), now that it is enforced.

**Slice (2026-11-26):** it also offers the sign-in session lifetime in minutes (1 to 43200; a lower platform ceiling is reported on saving), and says that a shorter time ends sessions already open, the administrator's own included.

**Slice (2026-11-29): password history in the settings screen (AS-CON-11, AS-USR-33).** The screen offers `password.historyCount` (5 to 24), shows 5 when none is stored and does not write the value unless it is changed. Tests: `settings-screen.test.tsx` (failed before the field existed). The browser run passes with the field on the screen but does not edit it.

**Slice (2026-12-01, spec 004 FR-USR-003, password change):** the settings screen offers password expiry in days, empty meaning off; not offered for the Platform Organization (AS-USR-43). Not run in a browser.

**Slice (2026-12-03): applications screen (FR-CON-004).** List with "show more", register, secret shown once, activate, deactivate (typed name), new secret (typed name, step-up). Tests: `applications-screen.test.tsx`, browser check. **Open:** editing an application, credentials list and revoke; system clients are not marked (the API does not say which they are).

**Slice (2026-12-03): user management (FR-CON-004).** Create and invite, invitation send/revoke, display name, lifecycle changes with a reason, require a password change. Tests: `user-management.test.tsx`, browser check. **Open:** MFA reset (contract and server disagree on `reason`), initial password, locale, timezone, attributes, invitation state display.

**Slice (2026-12-03): audit log (FR-CON-004).** Search with filters, details, integrity check that never presents an unanchored result as confirmed. Tests: `audit-screen.test.tsx`, browser check. **Open:** platform chain check.

**Slice (2026-12-03): roles (FR-CON-004).** List, create, change, delete custom roles. Tests: `roles-screen.test.tsx`, browser check. **Open:** assignment (no read of current assignments), parent role.

**Slice (2026-12-03): signing keys; administrator role change and disable.** Tests: `keys-screen.test.tsx`, `platform-admins-screen.test.tsx`, browser check.

**Slice (2026-12-03): MFA reset and platform administrators.** Tests: `user-management.test.tsx`, `platform-admins-screen.test.tsx`, browser check. **Open:** admin role and status change (no version in any response).

**Slice (2026-12-03): role assignment.** Roles of a user on the users screen (needs `role.read` and `role.assign`). Tests: `user-management.test.tsx`, browser check.

**Slice (2026-12-03): email (FR-CON-004).** Settings, templates, deliveries. Tests: `notifications-screen.test.tsx`, browser check.

**Slice (2026-12-03): legal hold and owner recovery (FR-CON-004).** Tests: `organization-safeguards.test.tsx`; browser check places a hold. **Open:** owner recovery not driven in a browser.

**Slice (2026-12-03): organization administration (FR-CON-004).** Tests: `organization-admin.test.tsx`; browser check. **Open:** lifecycle, invitation, import and rename not driven in a browser.

**Slice (2026-12-03): application editing and invitation status (FR-CON-004).** Tests: `application-edit.test.tsx`, `user-management.test.tsx`. **Open:** credential list/rotate/revoke (contract 008 lacks the list).

**Slice (2026-12-03): credentials and layout (FR-CON-004).** Tests: `application-edit.test.tsx`; browser check.

**Slice (2026-12-06): incident actions (FR-CON-004, G-44).** `KeysScreen`: "Also sign everyone out of this organization" on revocation for holders of `session.revoke_all` (unchecked by default; `ConfirmDialog` gained an `option` checkbox; test in `keys-screen.test.tsx`). `OrganizationsScreen`: "Sign out everyone in <name>" for holders of `session.revoke_tenant`, not for the Platform Organization (`tenant-sign-out.test.tsx`). **Open:** key revocation by a platform owner (needs a per-organization key list), the sign-out text "you included" is wrong for a tenant, neither seen in a browser with a real platform owner.

**Slice (2026-12-28): Scopes screen (FR-CON-004, FR-APP-005).** List, register, edit with `If-Match`, delete after typing the name; built-in scopes read-only. Tests: `scopes-screen.test.tsx`. **Not run:** in a browser, so the browser suite does not cover it.
