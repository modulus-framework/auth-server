# Tasks: Consent

**Spec**: `spec.md` · **Plan**: `plan.md` · **Regenerated** 2026-11-20 from the accepted spec and plan; re-validate with `/speckit.tasks` if the spec changes. Conventions: `docs/quality/spec-conventions.md` (test before implementation, `[P]` = parallel-safe, each task keeps the build green).

## Phase 1 — Setup
- [x] T001 Create module projects `Synvro.Modules.Consent.{Contracts,Domain,Application,Infrastructure,Api}` from the module template and register in the host. *Done-check:* `dotnet build` and `dotnet test tests/Architecture.Tests`
- [x] T002 Add schema `consent` migration skeleton, application-role grants and RLS policy template. *Done-check:* migrations apply on a clean database
- [x] T003 [P] Add Contracts: commands/queries DTOs, integration events from `contracts/contracts.md`. *Done-check:* build

## Phase 2 — Foundational
- [~] T004 Test: RLS returns zero rows when `app.organization_id` is unset and rows of another organization are never visible. *Done-check:* `dotnet test --filter Category=Isolation` *(2026-12-28: RLS is in the migrations; no isolation test was matched to this task on 2026-12-28)*
- [~] T005 Implement entity configurations, repositories and organization-context interceptor wiring. *Done-check:* isolation test passes *(2026-12-28: RLS is in the migrations; no isolation test was matched to this task on 2026-12-28)*

## Phase 3 — Requirements (ordered; each FR = test task then implementation task)
- [x] T006 [P] Test: AS-CNS-01 `[FR-CNS-001]`. *Done-check:* tests exist, tagged `FR=FR-CNS-001`, and fail for the right reason
- [~] T007 Implement `FR-CNS-001`: Consent screen listing requested scopes with localized descriptions. Records **granted** scopes, distinct f... *Done-check:* `dotnet test --filter "FR=FR-CNS-001"` green
- [x] T008 [P] Test: AS-CNS-02, AS-CNS-03 `[FR-CNS-002]`. *Done-check:* tests exist, tagged `FR=FR-CNS-002`, and fail for the right reason
- [~] T009 Implement `FR-CNS-002`: Modes per app: `implicit` (first-party), `required`, `explicit-every-time`; remembered with expiry. Increme... *Done-check:* `dotnet test --filter "FR=FR-CNS-002"` green
- [x] T010 [P] Test: AS-CNS-04 `[FR-CNS-003]`. *Done-check:* tests exist, tagged `FR=FR-CNS-003`, and fail for the right reason
- [x] T011 Implement `FR-CNS-003`: User view/revoke consent in Account Portal and admin review/revoke. Revocation revokes dependent refresh to... *Done-check:* `dotnet test --filter "FR=FR-CNS-003"` green
- [x] T012 [P] Test: AS-CNS-05 `[FR-CNS-004]`. *Done-check:* tests exist, tagged `FR=FR-CNS-004`, and fail for the right reason
- [x] T013 Implement `FR-CNS-004`: Consent reports by app and by user. *Done-check:* `dotnet test --filter "FR=FR-CNS-004"` green

## Final phase — Hardening and checkpoint
- [~] T014 OpenAPI for this module complete in `contracts/openapi.yaml`; contract tests and breaking-change diff green
- [ ] T015 Add every new organization-scoped endpoint to `Isolation.Tests`
- [~] T016 Extend redaction canary corpus; verify audit and metrics for every privileged command
- [ ] T017 Run `quickstart.md` end to end on a clean Compose stack (checkpoint)
- [ ] T018 Update `docs/requirements/traceability.csv` status to verified and the dependency inventory

**Slice (2026-12-25): administrator list, revoke and report; consent checked at refresh (FR-CNS-003 admin, FR-CNS-004, AS-CNS-05; T011 partly, T012, T013).** Project `Synvro.Modules.Consent.Api`, `consent.granted`/`consent.revoked`. This ends the limit "an expired consent does not end refresh tokens" below. Tests: `ConsentAdminTests`, a refresh case in `LoginFlowEndToEndTests.ConsentScreen`, `AuditTargetTests`. **Open:** Console screen, `consent.expired`, localization, a stack check of the admin side.

**Slice (2026-12-02): what a person granted, list and revoke (FR-CNS-001 store, FR-CNS-003 person side, AS-CNS-04).** Module `Synvro.Modules.Consent.{Contracts,Application,Infrastructure}` (T001 to T003, T005 as far as the person side goes), schema `consent.user_consents` (migration 0001: RLS, one live consent per person and application, erasure policy, no-new-data policy; added to the erasure steps, the seed and the worker). `IAccountConsents` (list, revoke) and `IConsentGrants` (grant), `GET /account/v1/consents` and `DELETE /account/v1/consents/{appId}` for the Account Portal's token; revoking ends the consent and then the application's token families and tokens for that person (`IUserApplicationTokenRevoker`, module 007), audited as the person (`consent.revoke`). `IApplicationNames` (module 008) gives the names. Tests: `ConsentStoreTests` (4, PostgreSQL), two end-to-end tests (one mutation-checked), erasure tests. **Not built:** the consent screen in the authorization flow and recording grants from it (FR-CNS-001, FR-CNS-002, AS-CNS-01 to AS-CNS-03), the granted-only scopes in tokens, expiry policy and the `consent.*` events, the admin side and the report (FR-CNS-003 admin, FR-CNS-004, AS-CNS-05). Until then third-party applications are still refused at authorization (`AuthorizationHandlers`), and nothing writes a consent outside tests, so the portal list is empty in practice.

**Slice (2026-12-03): the consent screen in the authorization flow (FR-CNS-001, FR-CNS-002; AS-CNS-01 to AS-CNS-04).** `/auth/consent` (server-rendered), `IAuthorizationConsent` and its single-use decisions (`consent.decisions`, migration 0002; bound to the session and the exact request, five minutes), `consentMode` on applications (spec 008), tokens carry granted scopes only, `prompt=none` gives `consent_required`, narrowing a consent ends the application's tokens for the person. Owner decisions: spec 012 section 7. Tests: `LoginFlowEndToEndTests.ConsentScreen` (7), `ConsentModeTests`; `compose-account-check.py` runs a third-party application through the screen, the token exchange and the revocation.
**Defect found and fixed:** revoking a consent never ended the application's tokens (the revoker compared module 008's application id with the protocol mirror's id; the earlier test used the mirror id and hid it). Present from 2026-12-02 to 2026-12-03.
**Not built:** admin list and revoke, reports (FR-CNS-003 admin, FR-CNS-004, AS-CNS-05); `consent.*` events; localization and scope descriptions beyond the built-ins (FR-APP-005); a browser and axe run of the screen. **Limits:** an expired consent does not end refresh tokens already issued; the revocation after a narrowed or revoked consent is a separate step after the consent is saved, so a failure there leaves tokens until they expire; an authorization running at the same moment as a revocation is not serialized against it.

**Slice (2026-12-31): consent-required scopes (FR-CNS-002; AS-CNS-06 to AS-CNS-08).** The consent service asks module 008 which requested scopes are flagged and offers them in every mode until approved on the screen; `consent.user_consents.approved_scopes` (migration `consent/0004`) keeps what was ticked, so a silent `implicit` record is no approval. Tests: `LoginFlowEndToEndTests.ConsentRequired` (5; with the rule disabled 4 fail, the fifth expects no question). Localization stays open.

**Slice (2026-12-28): scope texts on the consent screen (FR-CNS-001, FR-APP-005, AS-APP-33).** A registered scope is shown with its title and description (`IScopeDescriptions`, module 008); built-in scopes keep their fixed text. **Not built:** the consent-required flag (accepted in `docs/requirements/proposal-scopes.md`), localisation.
