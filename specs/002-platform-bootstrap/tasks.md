# Tasks: Platform bootstrap and administrators

**Spec**: `spec.md` · **Plan**: `plan.md` · **Regenerated** 2026-11-20 from the accepted spec and plan; re-validate with `/speckit.tasks` if the spec changes. Conventions: `docs/quality/spec-conventions.md` (test before implementation, `[P]` = parallel-safe, each task keeps the build green).

## Phase 1 — Setup
- [x] T001 Create module projects `Synvro.Modules.PlatformBootstrap.{Contracts,Domain,Application,Infrastructure,Api}` from the module template and register in the host. *Done-check:* `dotnet build` and `dotnet test tests/Architecture.Tests`
- [x] T002 Add schema `platform` migration skeleton, application-role grants and RLS policy template. *Done-check:* migrations apply on a clean database
- [x] T003 [P] Add Contracts: commands/queries DTOs, integration events from `contracts/contracts.md`. *Done-check:* build

## Phase 2 — Foundational
- [x] T004 Test: RLS returns zero rows when `app.organization_id` is unset and rows of another organization are never visible. *Done-check:* `dotnet test --filter Category=Isolation`
- [x] T005 Implement entity configurations, repositories and organization-context interceptor wiring. *Done-check:* isolation test passes

## Phase 3 — Requirements (ordered; each FR = test task then implementation task)
- [x] T006 [P] Test: AS-PLT-01, AS-PLT-02, AS-PLT-03 `[FR-PLT-001]`. *Done-check:* tests exist, tagged `FR=FR-PLT-001`, and fail for the right reason
- [x] T007 *(`Application/Setup`: token issued on start by `SetupTokenService` (console only, hash stored, 15 min), `CompleteSetupCommand` verifies under a row lock and completes exactly once; the identity (user + password) goes through `IPlatformIdentityPort`, implemented by module 004, so until then setup fails closed with 503 and the token is not consumed.)* Implement `FR-PLT-001`: On first start with an empty database the system shall enter *setup mode*, emit a one-time setup token to t... *Done-check:* `dotnet test --filter "FR=FR-PLT-001"` green
- [x] T008 [P] Test: AS-PLT-04 `[FR-PLT-002]`. *Done-check:* tests exist, tagged `FR=FR-PLT-002`, and fail for the right reason
- [ ] T009 *(partly done: the Platform Organization is created through the normal provisioning saga of module 001 with the reserved slug `platform` allowed; it stays `Provisioning` until the modules owning the `keys`, `rbac-defaults`, `console-client` and `notifications-defaults` steps report them. **Update 2026-11-24: `keys` (006), `rbac-defaults` (013) and `notifications-defaults` (003) now report through the outbox dispatcher (verified on the Compose stack); only `console-client` (007/008) is missing.** AS-PLT-04 (Active, Console client registered) therefore waits for those modules.)* Implement `FR-PLT-002`: The Platform Organization shall be created automatically, with the Identity Console registered as its confidential... *Done-check:* `dotnet test --filter "FR=FR-PLT-002"` green
- [x] T010 [P] Test: AS-PLT-05, AS-PLT-06 `[FR-PLT-003]`. *Done-check:* tests exist, tagged `FR=FR-PLT-003`, and fail for the right reason
- [~] T011 *(partly done: list, invite and update (role change, disable) with step-up, audit, ETag and the last-owner rule under row locks (AS-PLT-05, concurrency tested); since 2026-11-29 the invitation is mailed and accepting it activates the administrator (AS-PLT-22..24, slice below); forced MFA enrolment works (AS-PLT-06, `compose-mfa-check.py`). Not checked off: the done-check has not been reviewed for every scenario of FR-PLT-003; see the "Open" note of the slice.)* Implement `FR-PLT-003`: Platform administrators: invite, role-assign (owner/admin/security/auditor), disable. Platform owner count ... *Done-check:* `dotnet test --filter "FR=FR-PLT-003"` green
- [ ] T012 [P] Test: AS-PLT-07, AS-PLT-08 `[FR-PLT-004]`. *Done-check:* tests exist, tagged `FR=FR-PLT-004`, and fail for the right reason
- [~] T013 *(feature flags only, 2026-12-27: see spec 016 tasks; settings, ceilings and maintenance mode are not built)* Implement `FR-PLT-004`: Global settings, security policy ceilings, maintenance mode (read-only API + banner; auth continues unless ... *Done-check:* `dotnet test --filter "FR=FR-PLT-004"` green
- [ ] T014 [P] Test: AS-PLT-09 `[FR-PLT-005]`. *Done-check:* tests exist, tagged `FR=FR-PLT-005`, and fail for the right reason
- [ ] T015 Implement `FR-PLT-005`: System health and component status view. *Done-check:* `dotnet test --filter "FR=FR-PLT-005"` green
- [ ] T016 [P] Test: AS-PLT-10 `[FR-PLT-006]`. *Done-check:* tests exist, tagged `FR=FR-PLT-006`, and fail for the right reason
- [ ] T017 Implement `FR-PLT-006`: Platform dashboard statistics. *Done-check:* `dotnet test --filter "FR=FR-PLT-006"` green
- [ ] T018 [P] Test: AS-PLT-11, AS-PLT-12, AS-PLT-13, AS-PLT-14 `[FR-PLT-007]`. *Done-check:* tests exist, tagged `FR=FR-PLT-007`, and fail for the right reason
- [ ] T019 Implement `FR-PLT-007`: Break-glass: time-boxed, dual-approved, audited access grant to an organization's user data. *Done-check:* `dotnet test --filter "FR=FR-PLT-007"` green

## Final phase — Hardening and checkpoint
- [ ] T020 OpenAPI for this module complete in `contracts/openapi.yaml`; contract tests and breaking-change diff green
- [ ] T021 Add every new organization-scoped endpoint to `Isolation.Tests`
- [ ] T022 Extend redaction canary corpus; verify audit and metrics for every privileged command
- [ ] T023 Run `quickstart.md` end to end on a clean Compose stack (checkpoint)
- [ ] T024 Update `docs/requirements/traceability.csv` status to verified and the dependency inventory

**Slice (2026-11-24): bootstrap client.** Setup completion creates one first-party client (`admin` scope, machine to machine) with the `organization-owner` role assignment (`subject_type = client`) for the platform organization. The secret is shown once through `IBootstrapSecretSink`, stored hashed, and appears in no event. The repeat of the same event creates nothing. Test: `BootstrapAdminClientTests` (AS-PLT-04). Open: tenant organizations have no `console-client` reporter yet.

**Finding (2026-11-25): administration deadlock after setup.** The first owner gets `platform-owner` only, so nobody can assign organization roles or rotate the bootstrap secret. Open clarification in spec section 9 (gap G-11).

**Owner decisions of 2026-11-25 (spec amended).** Order of work: (1) specs [done]; (2) first owner with both roles, forced MFA for platform administrators, `ownerEmail` ownership (spec 001); (3) secrets delivered by file, 30-minute token (AS-PLT-03, AS-PLT-17); (4) revocation of exposed credentials and forced rotation (AS-PLT-18, one clarification open); (5) mandatory key validation (spec 000); (6) upgrade procedure for existing installations; (7) full verification on Docker and Podman.

**Slice (2026-11-25): first human owner (AS-PLT-15, AS-PLT-16, AS-PLT-06).** `IPlatformOwnerRolePort` (module 013, migration 0003: insert only for `synvro_platform`) grants `organization-owner` inside the setup transaction, audited `platform.setup.owner_roles`, idempotent, refused if another user owns the organization; setup fails closed with 503 `setup.authorization_unavailable` without it. An active platform administrator must enrol MFA at sign-in. Verified: PostgreSQL tests including rollback, and the Compose MFA check (real API only, bootstrap rotation, old secret refused). The permission catalogue is unchanged. **Open:** AS-PLT-17, AS-PLT-18 (enforcement), the 30-minute token, upgrade of existing installations.

**Review (2026-11-25): bootstrap client powers (gap G-13).** Done, no code change: `docs/requirements/g13-bootstrap-client-review.md`. Three routes to human accounts (G-15 to G-17). The bootstrap-secret part of AS-PLT-17 waits for the owner's decision on the client.

**Slice (2026-11-25): no bootstrap client (owner decision; closes G-13).** Setup provisions the admin sign-in client from `Platform:AdminSignInRedirectUris` and is refused with 503 `setup.admin_sign_in_unconfigured` without a valid one (AS-PLT-18, unit tested). `IBootstrapClientPort`, `IBootstrapRolePort` and the secret sink are removed, so nothing prints a client secret any more. Older slices above that describe the bootstrap client are history. **Open:** the setup token is still printed and lasts 15 minutes (AS-PLT-17); existing installations keep their old bootstrap client until the upgrade (G-14); the rewritten Compose checks pass on Docker Desktop (2026-11-25).

**Slice (2026-11-25): platform owner protection counts only owners who can sign in (AS-PLT-19).** `UpdatePlatformAdminHandler` takes the ownership lock; module 002 gives module 004 `IPlatformOwnerDirectory`.

**Slice (2026-11-25): setup token delivery (FR-PLT-001, AS-PLT-03, AS-PLT-17, AS-PLT-20; closes G-01).** The token lasts 30 minutes and is never written to a log or the console. `ISetupTokenDelivery`/`SetupTokenFile`: `setup-token` of mode 0600 in `Platform:SetupTokenDirectory` (0700; a link or wider mode is refused), written under a temporary name and renamed without overwriting. A start that cannot deliver (unread file, no directory, no Unix modes outside Development) leaves the stored token alone. The web host's `setup-token` argument prints it once and removes the file (rename, read, delete, so one caller only). Compose: in-memory `/tmp`. Older notes above that say the token goes to the console or lasts 15 minutes are history. Tests: `SetupTokenDeliveryTests`; Compose smoke check (modes 700/600 on Linux, once only, token in no log or event).

**Slice (2026-11-25, AS-PLT-21):** with `Console:Enabled`, setup creates `synvro-admin-console` as a confidential `web` client (authorization code only), secret to `platform/console-client` before the commit. Tests: `AdminSignInClientTests`, `OpenBaoPolicyTests`, `scripts/compose-console-check.py`. **Open:** rotation; moving an installation whose public client already exists.

**Slice (2026-11-25): platform reads need a platform caller (AS-PLT-07).** `PlatformAdminQueries` and module 001's `ReservedSlugReader` checked a permission that tenant roles carry; both now also require a platform caller. Tests: `PlatformAdminAuthorizationTests`, `compose-console-check.py`.

**Slice (2026-11-29): invitation and activation of platform administrators (FR-PLT-003, AS-PLT-22..24; closes G-38, owner decision).** Before it, no invitation was sent and nothing activated an invited administrator, so only the first-run owner worked. Migrations `0002_admin_invitations.sql` and module 004 `0010`; `IPlatformAdminInvitations`; `PlatformAdminInvitationConsumer`; the resend operation. Tests that failed first: `PlatformBootstrapIntegrationTests.AdminInvitations.cs` (AS-PLT-22, 23; real users module and database, mail captured at the sender); the AS-PLT-24 tests were written with the command. **Open:** administrators invited before this cannot be activated or invited again (their email stays taken); a disabled administrator's email cannot be invited again; an expired invitation is replaced only by sending again.

**Touched 2026-12-01 by spec 000 FR-FND-009 (task T024 there):** migration 0003: the database records and stamps administrator changes, and the Worker reports them.
