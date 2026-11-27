# Tasks: Audit and security events

**Spec**: `spec.md` · **Plan**: `plan.md` · **Regenerated** 2026-11-20 from the accepted spec and plan; re-validate with `/speckit.tasks` if the spec changes. Conventions: `docs/quality/spec-conventions.md` (test before implementation, `[P]` = parallel-safe, each task keeps the build green).

## Phase 1 — Setup
- [ ] T001 Create module projects `Synvro.Modules.AuditSecurityEvents.{Contracts,Domain,Application,Infrastructure,Api}` from the module template and register in the host. *Done-check:* `dotnet build` and `dotnet test tests/Architecture.Tests`
- [ ] T002 Add schema `audit` migration skeleton, application-role grants and RLS policy template. *Done-check:* migrations apply on a clean database
- [ ] T003 [P] Add Contracts: commands/queries DTOs, integration events from `contracts/contracts.md`. *Done-check:* build

## Phase 2 — Foundational
- [ ] T004 Test: RLS returns zero rows when `app.organization_id` is unset and rows of another organization are never visible. *Done-check:* `dotnet test --filter Category=Isolation`
- [ ] T005 Implement entity configurations, repositories and organization-context interceptor wiring. *Done-check:* isolation test passes

## Phase 3 — Requirements (ordered; each FR = test task then implementation task)
- [ ] T006 [P] Test: AS-AUD-01, AS-AUD-02 `[FR-AUD-001]`. *Done-check:* tests exist, tagged `FR=FR-AUD-001`, and fail for the right reason
- [ ] T007 Implement `FR-AUD-001`: Audit every event class in BRS 5.17, with actor, target, organization, outcome, IP, UA hash, correlation id, redac... *Done-check:* `dotnet test --filter "FR=FR-AUD-001"` green
- [ ] T008 [P] Test: AS-AUD-03, AS-AUD-04 `[FR-AUD-002]`. *Done-check:* tests exist, tagged `FR=FR-AUD-002`, and fail for the right reason
- [ ] T009 Implement `FR-AUD-002`: Integrity per F7 and verify endpoint `POST /audit/v1/verify?from&to` returning chain status. *Done-check:* `dotnet test --filter "FR=FR-AUD-002"` green
- [ ] T010 [P] Test: AS-AUD-05, AS-AUD-09 `[FR-AUD-003]`. *Done-check:* tests exist, tagged `FR=FR-AUD-003`, and fail for the right reason
- [ ] T011 Implement `FR-AUD-003`: Search/filter by user, application, event, outcome, time, correlation id with cursor paging. Export CSV/JSO... *Done-check:* `dotnet test --filter "FR=FR-AUD-003"` green
- [ ] T012 [P] Test: AS-AUD-06 `[FR-AUD-004]`. *Done-check:* tests exist, tagged `FR=FR-AUD-004`, and fail for the right reason
- [ ] T013 Implement `FR-AUD-004`: Retention by class with legal-hold override, partition-drop job, and per-organization configuration within platfor... *Done-check:* `dotnet test --filter "FR=FR-AUD-004"` green
- [ ] T014 [P] Test: AS-AUD-07 `[FR-AUD-005]`. *Done-check:* tests exist, tagged `FR=FR-AUD-005`, and fail for the right reason
- [ ] T015 Implement `FR-AUD-005`: Security events (failed login bursts, refresh reuse, key events, admin anomalies) with severity, and surfac... *Done-check:* `dotnet test --filter "FR=FR-AUD-005"` green
- [ ] T016 [P] Test: AS-AUD-08 `[FR-AUD-006]`. *Done-check:* tests exist, tagged `FR=FR-AUD-006`, and fail for the right reason
- [ ] T017 Implement `FR-AUD-006`: Redaction corpus tests (NFR-SEC-003, BR-025). *Done-check:* `dotnet test --filter "FR=FR-AUD-006"` green

**Slice (2026-11-26): the stored trail (parts of FR-AUD-001 and FR-AUD-002; T002, T004, T006 to T009 partly).** Project `Synvro.Modules.Audit.Infrastructure`, schema `audit` (events, chain heads). Every `audit.recorded` and platform-scope record of a committed transaction is in a per-scope hash chain (plan section 5); the application role reads only, organizations see only their own; `audit.verify_chain(scope)` reports the first missing, relinked or changed record. Tests: `AuditStoreTests` (AS-AUD-01, 03 and 04 as far as built), `compose-console-check.py` (the real hosts' records are all stored and every chain holds). **Open:** AS-AUD-01 in full (the command pipeline's records have no target, and no record has an IP or user-agent hash); AS-AUD-02 (sign-in success and failure, logout and revocation are **not audited**), and failure and denied outcomes generally; the verify endpoint, daily off-host anchors (without them, a database owner can rewrite a chain consistently) and a scheduled check; search and export; retention and legal hold; security events; the AS-AUD-08 corpus through all modules; the outbox keeps the audit rows too and nothing prunes them.

**Slice (2026-11-26): sign-in events (part of AS-AUD-02).** Written in the transaction of the change they describe: `user.sign_in` success (when the session is created, with the methods) and failure (anonymous actor, the account as target when the identifier matched one, a fixed code: `invalid_input`, `unknown_user`, `no_password`, `not_active`, `locked`, `wrong_password`); `user.mfa.verify` failure; `session.end` (the token was presented: logout, or replacement at a new sign-in) and `session.revoke` (system). What a person typed is never recorded. Migration 0002 keeps the outcome. Tests: `SignInAuditTests`, `compose-console-check.py`. **Open:** token revocation by a client at `/connect/revoke` (OpenIddict saves through its own context, so it needs its own design), token issuance, sessions that end by expiring, account lockout as a record of its own.

## Final phase — Hardening and checkpoint
- [ ] T018 OpenAPI for this module complete in `contracts/openapi.yaml`; contract tests and breaking-change diff green
- [ ] T019 Add every new organization-scoped endpoint to `Isolation.Tests`
- [ ] T020 Extend redaction canary corpus; verify audit and metrics for every privileged command
- [ ] T021 Run `quickstart.md` end to end on a clean Compose stack (checkpoint)
- [ ] T022 Update `docs/requirements/traceability.csv` status to verified and the dependency inventory

**Slice (2026-11-26): targets (part of FR-AUD-001, AS-AUD-01).** Every audited command declares what it acted on (`IAuditedCommand<TResponse>`; without a declaration it does not compile), with the id taken from the response for creations; the records for registration, password reset and the two system-created sign-in clients name theirs too. No migration (the store already kept a target). Tests: `AuditTargetTests` (a case per command; a new one fails until it has a case), `AuditStoreTests`, `RegistrationTests`, `PasswordResetTests`, `compose-console-check.py`. **Open:** IP and user-agent hash (owner question, spec section 9), before and after values or changed field names.

**Slice (2026-11-26): client address (part of FR-AUD-001; owner decision, spec section 9).** Migration 0003 (`ip_digest`, `hash_version` 2, `audit.event_addresses`, `verify_chain` reports `address`; version 1 records unchanged), one writer (`AuditOutbox`, architecture test), trusted proxies. Tests: `AuditAddressTests` (including an upgrade of a database with version 1 records), `ClientAddressTests`, `AuditWriterTests`, `compose-console-check.py`, `compose-registration-check.py`. **Open:** retention period and automatic deletion (needs the owner), the erasure workflow of ADR-018, user-agent hash, `X-Forwarded-Host` and `-Proto`, a real reverse proxy in front of the stack (not tested).

**Slice (2026-11-27): integrity check and daily anchors (part of FR-AUD-002, AS-AUD-03; owner decisions, spec section 9).** Projects `Audit.Contracts`, `.Application`, `.Api`. `POST /admin/v1/audit:verify` (the caller's organization, or the platform chain for platform callers; `audit.verify`; itself audited), migration 0004 (`verify_span`, `anchors`), the Worker's daily export into `Audit:Anchors:Directory`, development Compose volume. Tests: `AuditVerifyTests`, `AuditTargetTests`, `compose-console-check.py`. **Open:** nothing runs the check on a schedule or raises an alert; whether the folder is really off-host and protected cannot be checked by the software and no such storage was tested; anchors are not signed, so someone who can write both the folder and the database can forge them; a check reads the whole span and every anchor file of the chain, with no limit on its size or rate beyond the permission (not measured under load); the platform caller cannot check another organization's chain through the API; no Console screen.
