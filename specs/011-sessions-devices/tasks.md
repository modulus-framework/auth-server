# Tasks: Sessions and devices

**Spec**: `spec.md` · **Plan**: `plan.md` · **Regenerated** 2026-11-20 from the accepted spec and plan; re-validate with `/speckit.tasks` if the spec changes. Conventions: `docs/quality/spec-conventions.md` (test before implementation, `[P]` = parallel-safe, each task keeps the build green).

## Phase 1 — Setup
- [ ] T001 Create module projects `Synvro.Modules.SessionsDevices.{Contracts,Domain,Application,Infrastructure,Api}` from the module template and register in the host. *Done-check:* `dotnet build` and `dotnet test tests/Architecture.Tests`
- [ ] T002 Add schema `sessions` migration skeleton, application-role grants and RLS policy template. *Done-check:* migrations apply on a clean database
- [ ] T003 [P] Add Contracts: commands/queries DTOs, integration events from `contracts/contracts.md`. *Done-check:* build

## Phase 2 — Foundational
- [ ] T004 Test: RLS returns zero rows when `app.organization_id` is unset and rows of another organization are never visible. *Done-check:* `dotnet test --filter Category=Isolation`
- [ ] T005 Implement entity configurations, repositories and organization-context interceptor wiring. *Done-check:* isolation test passes

## Phase 3 — Requirements (ordered; each FR = test task then implementation task)
- [~] T006 (first slice done, see below) [P] Test: AS-SES-01 `[FR-SES-001]`. *Done-check:* tests exist, tagged `FR=FR-SES-001`, and fail for the right reason
- [~] T007 (first slice done, see below) Implement `FR-SES-001`: Server-side sessions in PostgreSQL with a Valkey cache. Created at authentication, rotated on privilege cha... *Done-check:* `dotnet test --filter "FR=FR-SES-001"` green
- [~] T008 (first slice done, see below) [P] Test: AS-SES-02, AS-SES-03 `[FR-SES-002]`. *Done-check:* tests exist, tagged `FR=FR-SES-002`, and fail for the right reason
- [~] T009 (first slice done, see below) Implement `FR-SES-002`: Organization policies: idle timeout, absolute lifetime, concurrent-session limit with strategy (`block|evict-oldes... *Done-check:* `dotnet test --filter "FR=FR-SES-002"` green
- [~] T010 [P] Test: AS-SES-04, AS-SES-05 `[FR-SES-003]`. *Done-check:* tests exist, tagged `FR=FR-SES-003`, and fail for the right reason
- [~] T011 Implement `FR-SES-003`: List sessions (own, admin), device/browser parsed from User-Agent, approximate location from IP **only when... *Done-check:* `dotnet test --filter "FR=FR-SES-003"` green
- [ ] T012 [P] Test: AS-SES-06 `[FR-SES-004]`. *Done-check:* tests exist, tagged `FR=FR-SES-004`, and fail for the right reason
- [ ] T013 Implement `FR-SES-004`: Unusual-session flag (new device fingerprint hash + IP network + UA) and new-login notification. *Done-check:* `dotnet test --filter "FR=FR-SES-004"` green
- [~] T014 [P] Test: AS-SES-07 `[FR-SES-005]`. *Done-check:* tests exist, tagged `FR=FR-SES-005`, and fail for the right reason
- [~] T015 Implement `FR-SES-005`: Device registration is optional in R1; where present it uses a server-issued enrollment credential with a p... *Done-check:* `dotnet test --filter "FR=FR-SES-005"` green

- [ ] T016 [P] Test: AS-SES-08 `[FR-SES-006]`. *Done-check:* tests exist, tagged `FR=FR-SES-006`, and fail for the right reason
- [ ] T017 Implement `FR-SES-006`: Device lock policy (`off|monitor|enforce`, per-scope tightening, approval mode, max devices, self-lockout guard, step-up). *Done-check:* `dotnet test --filter "FR=FR-SES-006"` green
- [ ] T018 [P] Test: AS-SES-09, AS-SES-10, AS-SES-11 `[FR-SES-007]`. *Done-check:* tests exist, tagged `FR=FR-SES-007`, and fail for the right reason
- [ ] T019 Implement `FR-SES-007`: Enforcement at authentication: device proof from an `Approved` device or generic `device_not_authorized`; fail closed; `IDeviceGate`. *Done-check:* `dotnet test --filter "FR=FR-SES-007"` green
- [ ] T020 [P] Test: AS-SES-12 `[FR-SES-008]`. *Done-check:* tests exist, tagged `FR=FR-SES-008`, and fail for the right reason
- [ ] T021 Implement `FR-SES-008`: Bind sessions and refresh-token families to `device_id`; re-check on issue and refresh; revoke on suspend/revoke. *Done-check:* `dotnet test --filter "FR=FR-SES-008"` green
- [~] T022 [P] Test: AS-SES-13, AS-SES-14 `[FR-SES-009]`. *Done-check:* tests exist, tagged `FR=FR-SES-009`, and fail for the right reason
- [ ] T023 Implement `FR-SES-009`: Enrollment requests and approval (admin, existing device, enrollment code), pending expiry, notifications. *Done-check:* `dotnet test --filter "FR=FR-SES-009"` green
- [~] T024 [P] Test: AS-SES-15 `[FR-SES-010]`. *Done-check:* tests exist, tagged `FR=FR-SES-010`, and fail for the right reason
- [~] T025 Implement `FR-SES-010`: Device management for administrators and users, device limit, last-device warning. *Done-check:* `dotnet test --filter "FR=FR-SES-010"` green
- [ ] T026 [P] Test: AS-SES-16 `[FR-SES-011]`. *Done-check:* tests exist, tagged `FR=FR-SES-011`, and fail for the right reason
- [ ] T027 Implement `FR-SES-011`: `monitor` mode reporting and emergency switch to `monitor`/`off`. *Done-check:* `dotnet test --filter "FR=FR-SES-011"` green
- [~] T028 [P] Test: AS-SES-17 `[FR-SES-012]`. *Done-check:* tests exist, tagged `FR=FR-SES-012`, and fail for the right reason
- [~] T029 Implement `FR-SES-012`: Audit, redaction and erasure of device data. *Done-check:* `dotnet test --filter "FR=FR-SES-012"` green

## First slice (2026-11-22)
Done: `Synvro.Modules.Sessions.{Contracts,Application,Infrastructure}`, schema `sessions.sessions` with RLS (no DELETE for the app role), `ISessionService`: create, validate, revoke, revoke all for a user; idle and absolute lifetimes; hash-only token storage. 14 unit and 5 real-database tests.
Open: per-organization policies (FR-SES-002), concurrent-session limit with `block` or `evict-oldest`, listing and admin revoke, device parsing and approximate location, device registry and `IDeviceGate`, login notifications, back-channel logout feed, retention pruning, Api project and OpenAPI.

**Slice (2026-11-26): absolute lifetime per organization (AS-SES-18, AS-SES-19; part of FR-SES-002, T008 and T009).** `IOrganizationSessionPolicy` (module 001 Contracts) reads `settings.session.absoluteLifetimeMinutes`, 720 when never chosen, within the platform ceiling, and fails closed. A session ends at the earlier of the end fixed at sign-in and sign-in plus the current setting; the token endpoint refuses code and refresh exchanges of a sign-in past that. Tests: `SessionTests`, `SessionsIntegrationTests`, `SessionLifetimePolicyTests`, `AuthorizationCodeTests`, `LoginFlowEndToEndTests`, `compose-console-check.py`. **Open:** idle timeout per organization (fixed 1 hour, so AS-SES-02 is only partly met), concurrent limit (AS-SES-03), remember-me, the session-policy API of the contract; the open questions in spec section 9.

**Slice (2026-11-26):** creating, ending and revoking a session write their audit record in the same transaction (spec 015, AS-AUD-02). The session store and service are scoped, for the request's correlation id.

## Slice (2026-12-06): a user's sessions in the admin API (T010, T011 partial; T001, T030, T031 partial)
`GET .../users/{userId}/sessions`, `DELETE .../sessions/{sessionId}`, `POST .../sessions:revoke-all` (new `Sessions.Api` project), with `session.read` and `session.revoke`, step-up on both revocations, audit `session.revoke` and `session.revoke_all` with the administrator as actor; the Console's user panel lists and ends them. Tests: `LoginFlowEndToEndTests.AdminSessions.cs` (4, real token endpoint, admin bearer check and PostgreSQL; permissions and step-up faked there), `AuditTargetTests`, `console/test/user-sessions.test.tsx`, `compose-console-check.py` (a tenant owner ends their second browser's session). The step-up, owner-of-session and token-revocation safeguards were each removed once and a test failed. AS-SES-21 to AS-SES-23. **Not verified:** that back-channel logout is queued through these three operations (the revoker is shared with paths that test it); ending all sessions on the Compose stack. **Not built:** device, browser, address, location; organization-wide sign-out (proposal in `docs/requirements/proposal-organization-sign-out.md`); `session.revoked` events; the session-policy API. Sessions and tokens commit apart from the command's audit record: after a failure the request is repeated to finish. A `unit-admin` assigned in the organization can end any user's sessions, the owner's included, until units exist.

## Slice (2026-12-06): sign out everyone in an organization (FR-SES-013, AS-SES-24 to AS-SES-26)
`POST /admin/v1/organizations/{id}/sessions:revoke-all`, permission `session.revoke_all` (organization-owner, security-admin), step-up, reason. Table `sessions.organization_sign_outs` (migration 0004, with erasure and RLS); `SessionRecord.SignedOutBefore` makes sessions, codes and refresh tokens of earlier sign-ins fail; `AdminBearer` refuses admin tokens whose `auth_time` is before it; `IOrganizationTokenRevoker` revokes person families with back-channel logouts. Tests: `LoginFlowEndToEndTests.AdminSessions.cs` (3) and `AuthorizationCodeTests.AdminSessionLimit.cs` (1); Console `SignOutEveryone`; `compose-console-check.py`. **Done 2026-12-06:** Worker sweep (`SignOutSweep.cs`, `PersonTokenSweep.cs`, migration 0005; AS-SES-28 to AS-SES-31; tests `SignOutSweepTests`, `PersonTokenSweepTests`) and the gate's read of its time from PostgreSQL (it always returned null before). **Alert:** `SignOutSweepStalled`. **Open:** a time gate that the access token of an application checking offline ignores, `userinfo` of tokens already issued.

## Final phase — Hardening and checkpoint
- [ ] T030 OpenAPI for this module complete in `contracts/openapi.yaml`; contract tests and breaking-change diff green
- [ ] T031 Add every new organization-scoped endpoint to `Isolation.Tests`
- [ ] T032 Extend redaction canary corpus; verify audit and metrics for every privileged command
- [ ] T033 Run `quickstart.md` end to end on a clean Compose stack (checkpoint)
- [ ] T034 Update `docs/requirements/traceability.csv` status to verified and the dependency inventory

**Slice (2026-11-29): the administrators' limit of 8 hours (AS-SES-20, part of FR-SES-002).** A limit on admin access counted from `auth_time` (owner decision), enforced in module 007: authorize, code and refresh token exchange, the access token's lifetime, and the admin API. Tests: `AuthorizationCodeTests.AdminSessionLimit.cs` (real OpenIddict pipeline and PostgreSQL, sessions faked); each of the four checks was removed in turn and a test failed. Not run against a real stack for 8 hours. Compose smoke and tenant checks passed on Linux; the invitation, mail, MFA, registration and Console checks and the browser run passed on Windows with Docker Desktop later the same day.

**Slice (2026-12-01, spec 004 FR-USR-003, password change):** `ISessionRotation.FindLiveAsync` answers whether a session is still live, for the account API; a password change keeps only the session that made it.

## Slice (2026-12-02): the person's own sessions through the Account Portal (T010, T011 partial)
`IAccountSessions` (list, end one, end others; ended as the person, audited `session.end`), `GET/DELETE /account/v1/sessions`, `POST /account/v1/sessions:revoke-all` for the portal's token; ended sessions lose their token families and queue back-channel logouts. Tests: `LoginFlowEndToEndTests.AccountSessions.cs` (3). **Not built:** device/browser from the User-Agent, location (GeoIP), `unusual`, cursor paging (first 100 are returned), admin listing, "logout everywhere" for the current session, AS-SES-05 test (nothing shows a location because none is stored).

## Slice (2026-12-06): a platform owner signs out a tenant (FR-SES-013, AS-SES-27)
`SignOutTenantCommand` / `SignOutTenantHandler` / `SignOutTenantTrail` (Sessions.Application): the same organization sign-out route accepts another organization for a caller acting on the platform who holds `platform-owner` now (permission `session.revoke_tenant`, step-up, reason); two audit trails; the Platform Organization is refused (409), an unknown or erasing one is 404, a non-platform caller keeps getting 404. `IOrganizationExistence` added to module 001's contract. Tests: `SignOutTenantTests` (Sessions.Tests, fakes), `OrganizationExistenceTests` (real PostgreSQL), `AuditTargetTests` case. **Not done:** end-to-end with a real platform owner, a Console button, Compose check.

**Slice (2026-12-07): the platform's sign-out of another organization, and suspension (FR-SES-013, AS-SES-27, AS-RLM-50).** `ITenantTokenSignOut` (Protocol.Contracts) queues another organization's logouts in that organization's own scope, with its issuer (`TenantTokenSignOut`, Protocol.Infrastructure). Before, `IOrganizationTokenRevoker` refused any organization but the request's, so a platform command could not sign out a tenant's token families: `SignOutTenantHandler` and the key revocation with `signOutEveryone` now use the new contract. Suspension uses it too (AS-RLM-50, module 001). Tests: `AuthorizationCodeTests.TenantSignOut.cs` (3, real PostgreSQL: the logout names the tenant's issuer; the organization's own revoker still refuses; an inactive organization queues nothing), `KeyLifecycleTests` (`A_platform_owner_revoking_another_organizations_key_with_sign_out_signs_out_that_organization`), `SignOutTenantTests` fakes updated. **Not verified:** the back-channel logouts reaching a relying party for a tenant after a platform sign-out, on the Compose stack.

**Note (2026-12-17, FR-SES-013).** The sign-out gate compares whole seconds, so tokens of a sign-in made in the very second of the sign-out stay valid. Closing it was tried and reverted: it refused a person signing in again at once (AS-SES-25). For the owner.

**Slice (2026-12-20): ended sessions are deleted after 30 days (FR-SES-014, FR-FND-010, AS-SES-32).** Module migration `0006`; the job is module 000's.

**Slice (2026-12-25, AS-SES-27, G-52):** `SignOutTenantHandler` enters the platform scope (`IPlatformTrailAccess`) before the two audit records; without it the tenant's copy broke row-level security. Test on a real database: `SignOutTenantCommandTests`.

**Slice (2026-12-26): the device registry (FR-SES-005, FR-SES-010; AS-SES-07, part of AS-SES-13, AS-SES-15, AS-SES-17).** Migration `0007`: `device_registrations`, `device_challenges` (RLS, erasure). `IDeviceEnrollment` (single-use 60 s challenge; ECDSA P-256 signature over purpose, issuer, person, challenge and nonce; Pending for 72 h; at most 3 per person; one key one registration) and `IAccountDevices`. Admin routes `.../users/{userId}/devices` and `:approve|:reject|:suspend|:reinstate|:revoke` (step-up except reject), `GET|DELETE /account/v1/devices`. Events `device.*` with ids only; devices are in the personal data export and go with the person. Tests: `DeviceRegistryTests`, `LoginFlowEndToEndTests.Devices.cs`, `AuditTargetTests`, erasure seed. **Not built:** nothing calls the enrolment contract yet (the sign-in pages, T019); the device policy and `IDeviceGate`; binding of sessions and tokens (so suspending or revoking a device ends nothing yet); enrollment codes and approval from a device; notices; the readiness report; `userAgent` and a stored decision `reason`; Console and Account Portal screens.
