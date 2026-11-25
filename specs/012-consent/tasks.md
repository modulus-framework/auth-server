# Tasks: Consent

**Spec**: `spec.md` · **Plan**: `plan.md` · **Regenerated** 2026-11-20 from the accepted spec and plan; re-validate with `/speckit.tasks` if the spec changes. Conventions: `docs/quality/spec-conventions.md` (test before implementation, `[P]` = parallel-safe, each task keeps the build green).

## Phase 1 — Setup
- [ ] T001 Create module projects `Synvro.Modules.Consent.{Contracts,Domain,Application,Infrastructure,Api}` from the module template and register in the host. *Done-check:* `dotnet build` and `dotnet test tests/Architecture.Tests`
- [ ] T002 Add schema `consent` migration skeleton, application-role grants and RLS policy template. *Done-check:* migrations apply on a clean database
- [ ] T003 [P] Add Contracts: commands/queries DTOs, integration events from `contracts/contracts.md`. *Done-check:* build

## Phase 2 — Foundational
- [ ] T004 Test: RLS returns zero rows when `app.organization_id` is unset and rows of another organization are never visible. *Done-check:* `dotnet test --filter Category=Isolation`
- [ ] T005 Implement entity configurations, repositories and organization-context interceptor wiring. *Done-check:* isolation test passes

## Phase 3 — Requirements (ordered; each FR = test task then implementation task)
- [ ] T006 [P] Test: AS-CNS-01 `[FR-CNS-001]`. *Done-check:* tests exist, tagged `FR=FR-CNS-001`, and fail for the right reason
- [ ] T007 Implement `FR-CNS-001`: Consent screen listing requested scopes with localized descriptions. Records **granted** scopes, distinct f... *Done-check:* `dotnet test --filter "FR=FR-CNS-001"` green
- [ ] T008 [P] Test: AS-CNS-02, AS-CNS-03 `[FR-CNS-002]`. *Done-check:* tests exist, tagged `FR=FR-CNS-002`, and fail for the right reason
- [ ] T009 Implement `FR-CNS-002`: Modes per app: `implicit` (first-party), `required`, `explicit-every-time`; remembered with expiry. Increme... *Done-check:* `dotnet test --filter "FR=FR-CNS-002"` green
- [ ] T010 [P] Test: AS-CNS-04 `[FR-CNS-003]`. *Done-check:* tests exist, tagged `FR=FR-CNS-003`, and fail for the right reason
- [ ] T011 Implement `FR-CNS-003`: User view/revoke consent in Account Portal and admin review/revoke. Revocation revokes dependent refresh to... *Done-check:* `dotnet test --filter "FR=FR-CNS-003"` green
- [ ] T012 [P] Test: AS-CNS-05 `[FR-CNS-004]`. *Done-check:* tests exist, tagged `FR=FR-CNS-004`, and fail for the right reason
- [ ] T013 Implement `FR-CNS-004`: Consent reports by app and by user. *Done-check:* `dotnet test --filter "FR=FR-CNS-004"` green

## Final phase — Hardening and checkpoint
- [ ] T014 OpenAPI for this module complete in `contracts/openapi.yaml`; contract tests and breaking-change diff green
- [ ] T015 Add every new organization-scoped endpoint to `Isolation.Tests`
- [ ] T016 Extend redaction canary corpus; verify audit and metrics for every privileged command
- [ ] T017 Run `quickstart.md` end to end on a clean Compose stack (checkpoint)
- [ ] T018 Update `docs/requirements/traceability.csv` status to verified and the dependency inventory
