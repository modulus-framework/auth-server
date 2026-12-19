# Tasks: MFA / TOTP and recovery codes

**Spec**: `spec.md` · **Plan**: `plan.md` · **Regenerated** 2026-11-20 from the accepted spec and plan; re-validate with `/speckit.tasks` if the spec changes. Conventions: `docs/quality/spec-conventions.md` (test before implementation, `[P]` = parallel-safe, each task keeps the build green).

> 2026-11-23: FR-MFA-004 enforcement by organization is implemented in module 009 (enrol at login, see its `tasks.md`); `IMfaService` gained `ResolveEnrollmentChallengeAsync` and `CompleteEnrollmentChallengeAsync`. Application enforcement is done too (008 `mfa_required`); group enforcement remains open.

## Phase 1 — Setup
- [~] T001 (Contracts, Application, Infrastructure and tests created and registered in the Web host and migrator; Domain and Api later) Create module projects `Synvro.Modules.MfaTotp.{Contracts,Domain,Application,Infrastructure,Api}` from the module template and register in the host. *Done-check:* `dotnet build` and `dotnet test tests/Architecture.Tests`
- [x] T002 Add schema `mfa` (the plan says `mfa`; this line said `authn`) migration skeleton, application-role grants and RLS policy template. *Done-check:* migrations apply on a clean database
- [ ] T003 [P] Add Contracts: commands/queries DTOs, integration events from `contracts/contracts.md`. *Done-check:* build

## Phase 2 — Foundational
- [x] T004 Test: RLS returns zero rows when `app.organization_id` is unset and rows of another organization are never visible. *Done-check:* `dotnet test --filter Category=Isolation`
- [ ] T005 Implement entity configurations, repositories and organization-context interceptor wiring. *Done-check:* isolation test passes

## Phase 3 — Requirements (ordered; each FR = test task then implementation task)
- [x] T006 [P] Test: AS-MFA-01 `[FR-MFA-001]`. *Done-check:* tests exist, tagged `FR=FR-MFA-001`, and fail for the right reason
- [~] T007 (service done; HTTP endpoints and QR page open) Implement `FR-MFA-001`: TOTP enrollment (RFC 6238, SHA-1/6 digits/30 s default for app compatibility, window ±1), QR via `otpauth:/... *Done-check:* `dotnet test --filter "FR=FR-MFA-001"` green
- [x] T008 [P] Test: AS-MFA-02, AS-MFA-03 `[FR-MFA-002]`. *Done-check:* tests exist, tagged `FR=FR-MFA-002`, and fail for the right reason
- [x] T009 Implement `FR-MFA-002`: Replay protection: a TOTP time-step is accepted once per user. Failed attempts rate-limited, lock on thresh... *Done-check:* `dotnet test --filter "FR=FR-MFA-002"` green
- [x] T010 [P] Test: AS-MFA-04 `[FR-MFA-003]`. *Done-check:* tests exist, tagged `FR=FR-MFA-003`, and fail for the right reason
- [x] T011 Implement `FR-MFA-003`: Recovery codes: 10 single-use codes shown once, regenerate invalidates old, each use audited and notified. *Done-check:* `dotnet test --filter "FR=FR-MFA-003"` green
- [~] T012 [P] (AS-MFA-06 done) Test: AS-MFA-05, AS-MFA-06 (add: administrator-assisted recovery, including ending a lock) `[FR-MFA-004]`. *Done-check:* tests exist, tagged `FR=FR-MFA-004`, and fail for the right reason
- [ ] T013 (follow-up recorded by the owner: administrator-assisted MFA recovery for users who lost authenticator and recovery codes, also ending an active lock; step-up, audited, user notified) Implement `FR-MFA-004`: Enforcement by organization, application and group. Admin reset (step-up, audited, user notified). Removal require... *Done-check:* `dotnet test --filter "FR=FR-MFA-004"` green
- [ ] T014 [P] Test: AS-MFA-07 `[FR-MFA-005]`. *Done-check:* tests exist, tagged `FR=FR-MFA-005`, and fail for the right reason
- [ ] T015 Implement `FR-MFA-005`: Trusted-device ("remember this browser") using **server-issued signed token bound to session policy and use... *Done-check:* `dotnet test --filter "FR=FR-MFA-005"` green
- [ ] T016 [P] Test: AS-MFA-08 `[FR-MFA-006]`. *Done-check:* tests exist, tagged `FR=FR-MFA-006`, and fail for the right reason
- [ ] T017 Implement `FR-MFA-006`: Email OTP (R1.1) as secondary factor with rate limits. Other methods (SMS OTP, passkeys) are slotted via `I... *Done-check:* `dotnet test --filter "FR=FR-MFA-006"` green
- [ ] T018 [P] Test: AS-MFA-10 `[FR-MFA-007]`. *Done-check:* tests exist, tagged `FR=FR-MFA-007`, and fail for the right reason
- [ ] T019 Implement `FR-MFA-007`: MFA audit history. *Done-check:* `dotnet test --filter "FR=FR-MFA-007"` green

- [ ] T020 [P] Test: AS-MFA-09 `[FR-MFA-008]`. *Done-check:* tests exist, tagged `FR=FR-MFA-008`, and fail for the right reason
- [ ] T021 Implement `FR-MFA-008`: `IAuthenticator` contract, capability descriptor, registry; deliver TOTP and recovery codes through it. *Done-check:* `dotnet test --filter "FR=FR-MFA-008"` green

**Slice (2026-12-02): the account API (FR-MFA-001, FR-MFA-003, FR-MFA-004).** `/account/v1/mfa` for the Account Portal's token (`AccountMfaApi`): status, begin, activate, remove, regenerate; second step required to change or remove; 3+ end-to-end tests. Contract additions are proposed (`contract-changes.md`). The QR image is still open (no library on the approved list).

**Slice (2026-11-26):** every refused second-step code, counted or refused while locked, is audited (spec 015, AS-AUD-02). The MFA audit history (AS-MFA-10) is still open.

## Final phase — Hardening and checkpoint
- [ ] T022 OpenAPI for this module complete in `contracts/openapi.yaml`; contract tests and breaking-change diff green
- [ ] T023 Add every new organization-scoped endpoint to `Isolation.Tests`
- [ ] T024 Extend redaction canary corpus; verify audit and metrics for every privileged command
- [ ] T025 Run `quickstart.md` end to end on a clean Compose stack (checkpoint)
- [ ] T026 Update `docs/requirements/traceability.csv` status to verified and the dependency inventory

## Slices
**TOTP slice.** Module `Synvro.Modules.MfaTotp.{Contracts,Application,Infrastructure}`, schema `mfa` (`totp_factors`, RLS FORCE, no DELETE grant yet). `IMfaService`: begin enrolment (fresh 160-bit secret, Base32 and `otpauth://` URI returned once), confirm (activates; the confirming code's step is consumed), verify. TOTP per RFC 6238 (vectors tested), window ±1, the last accepted step is stored and only a newer step is accepted, atomically in one UPDATE, so concurrent presentations of one code succeed once; an older step than the last accepted one is a replay too. Secret sealed with AES-256-GCM (`Mfa:SecretKey`, 32 bytes base64; interim until module 006) with organization and user as authenticated data; no key means nothing works. Consecutive wrong codes lock the factor progressively (see the lockout decision below), even against the right code, and log `mfa.totp_locked` (ids only; module 015 will take it). Failures are counted per factor, so other users and organizations are unaffected. Tests: 20 unit (`MfaTotp.Tests`) and 10 on PostgreSQL (`Isolation.Tests/MfaTotpIntegrationTests`). **Lockout decision (owner, superseding the first version of this slice):** progressive lockout identical to module 004: from the fifth consecutive failure 15 minutes, doubling with every further five failures, at most 24 hours; success resets the counter (a recovery code success too); no failure window; locks are computed in `MfaPolicy.LockedUntil` and always expire by themselves; the counter is per account, per-IP limits come with ADR-009; one central `MfaPolicy`, no per-organization setting. Migration 0003 drops the unused window column. Replaces "5 in 10 minutes, lock 10 minutes". Open: enforcement, admin reset, removal with re-authentication (FR-MFA-004), trusted browser, email OTP, audit history, `IAuthenticator` registry, the 009 login step, HTTP endpoints and OpenAPI.

**Recovery code slice.** `mfa.recovery_codes` (RLS FORCE; the only table with a DELETE grant). `RegenerateRecoveryCodesAsync` returns 10 codes of 80 bits shown as `ABCD-EFGH-JKLM-NPQR`, only for an active factor; stored as SHA-256 of the normalised code; the whole old set is deleted in the same transaction. `VerifyRecoveryCodeAsync` accepts any case, dashes or spaces, consumes the code with a single UPDATE (one winner under concurrency) and raises `RecoveryCodeUsed` (log `mfa.recovery_code_used`: ids and remaining count). Wrong codes use the same failure counter and lock as TOTP (AS-MFA-03), so recovery codes cannot be brute-forced around the lock. Tests: 9 unit and 1 on PostgreSQL (isolation, hashes, concurrency, regenerate). Open: the user notification (module 003).

**Login challenge slice.** `mfa.login_challenges` (token stored as SHA-256, expires after 5 minutes, one successful use). `CreateLoginChallengeAsync` / `VerifyLoginChallengeAsync` on `IMfaService`: a six-digit code is checked as TOTP, anything else as a recovery code, always for the challenge's own user; success consumes the challenge atomically (concurrent correct submissions: one wins) and returns the AMR values; a wrong code leaves the challenge usable but counts towards the account lock. New outcome `ChallengeInvalid`. The 5-minute lifetime is proposed (`MfaPolicy.ChallengeLifetime`). Tests: 7 unit, 1 on PostgreSQL, and the end-to-end ones of module 009.

**Account pages.** Enrolment, confirmation and recovery codes are reachable by users through module 009's account security page (see its `tasks.md`); the JSON API and OpenAPI of T022 are still open.

**Removal slice (FR-MFA-004, AS-MFA-06).** `IMfaService.RemoveTotpAsync`: the user's own authenticator, all recovery codes and open challenges are deleted in one transaction (migration 0005 grants DELETE on `totp_factors`) after a current app code or an unused recovery code is presented, under the same replay protection and progressive lock as a sign-in; event `mfa.totp_removed` (log; notification waits for module 003). "Recent re-authentication" is implemented as: the code is presented at the moment of removal, and module 009 only offers removal to a session that passed the second step (AMR `mfa`); the spec gives no age for it (AS-AUT-09 uses `max_age=300` as an example for step-up in general). Tests: 3 unit, 1 on PostgreSQL (other organization untouched), 2 end-to-end on the account page. Open under FR-MFA-004: enforcement by organization, application and group (needs module 008 and 013 data and organization settings), administrator reset with step-up, audit and notification (permission `user.mfa.reset`), and the follow-up for administrator-assisted recovery.

**Slice: administrator reset (FR-MFA-004, AS-MFA-05).** `ResetUserMfaCommand` (`user.mfa.reset`, step-up, audited) removes the authenticator, recovery codes, open challenges and any active lock of one user and emits `mfa.reset` (ids only); this also covers the administrator-assisted recovery follow-up. Test on PostgreSQL: another organization cannot reset, other users untouched, the user can enrol again at once. Open: HTTP endpoint (needs the management API), user notification (module 003), enforcement by organization/application/group.

**Slice: admin reset endpoint.** `Synvro.Modules.MfaTotp.Api`: `POST /admin/v1/organizations/{organizationId}/users/{userId}/mfa:reset` (204; 404 for another organization or a user with nothing to reset). Step-up, permission and audit come from the command pipeline.

**Slice (2026-11-24): administrator reset notice (FR-MFA-004, AS-MFA-05).** The `mfa.reset` event now reaches the user: `MfaResetNoticeConsumer` (module 004, which owns email and locale; `users.mfa-reset-notice`) enqueues the `mfa-change` template (variables `change`, `time`; dedupe key `mfa-reset:{event id}`) to the user's verified address in their locale (fallback `en`); a user without a verified address gets nothing, the audit event stays. `IUserContactStore`/`PostgresUserContactStore` read the contact under RLS. Tests: `MfaResetNoticeTests` (4), `UserContactStoreTests` (2, real PostgreSQL). Not run in Compose (a reset needs step-up). **Still open:** the notice for recovery-code use and regeneration (AS-MFA-04, FR-MFA-003): `IMfaService` emits no event for them yet, so it needs one new event type first; notices for enrolment and removal are not in the spec.

**Slice (2026-11-25): recovery-code use is audited and notified (FR-MFA-003, AS-MFA-04).** `ConsumeRecoveryCodeAsync` now writes, in the transaction that consumes the code, the audit record `user.mfa.recovery_code.use` (actor and target: the user) and the event `mfa.recovery_code_used` (ids only); a wrong, reused or locked-out code writes neither. Before this a use was only logged. `MfaRecoveryCodeNoticeConsumer` (module 004) sends the `mfa-change` template (dedupe key `mfa-recovery-code:{event id}`). This covers sign-in and authenticator removal with a recovery code. `IMfaService` and `ITotpStore` are now scoped, so the records carry the request's correlation id. The `time` in both MFA notices is now when the change happened (it was the delivery time). Correction to the slice above: the spec asks for no notice on regeneration, only that old codes stop working, so none is sent. Tests: 1 on PostgreSQL (concurrency, no code or hash in any payload, other organization), 1 unit. Not run in Compose.

**Slice (2026-11-25): MFA in Compose.** The stack had no `Mfa:SecretKey`, so every enrolment answered 500; added (`MFA_SECRET_KEY`), guarded by `ComposeConfigurationTests`. `scripts/compose-mfa-check.py` passes on Podman: enrolment, recovery-code sign-in and notice, reuse refused, reset refused without a second factor, reset with step-up and its notice, each mail once, audit records with the request correlation ids, no recovery code in mail or logs. It sets the owner's organization role by SQL because no API path can (gap G-11). This replaces the "not run in Compose" notes above.

**Update (2026-11-25):** the MFA Compose check no longer writes to the database; the owner uses the real API.

**Slice (2026-11-25): versioned sealing key (FR-FND-005).** `AesGcmSecretProtector` requires a valid key at construction. Records sealed with key version 1 keep the earlier form (`1 | nonce | tag | ciphertext`), so existing rows and a rollback keep working; later versions write `2 | version | ...`. After moving to version 2 the previous release cannot read new records. Tests: `SecretKeyVersionTests`.

**Slice (2026-11-28): lock event (spec 004, AS-USR-27).** The TOTP store publishes `mfa.locked` (user id only) in the transaction that sets the second step's lock; module 004 emails the user.

**Test fix (2026-12-17).** `Recovery_codes_...single_use_under_concurrency` no longer assumes how many losing codes still count after the winner reset the failure counter; it sends wrong codes until the lock engages. No product change.
