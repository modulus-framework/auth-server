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

## Final phase — Hardening and checkpoint
- [ ] T018 OpenAPI for this module complete in `contracts/openapi.yaml`; contract tests and breaking-change diff green
- [ ] T019 Add every new organization-scoped endpoint to `Isolation.Tests`
- [ ] T020 Extend redaction canary corpus; verify audit and metrics for every privileged command
- [ ] T021 Run `quickstart.md` end to end on a clean Compose stack (checkpoint)
- [ ] T022 Update `docs/requirements/traceability.csv` status to verified and the dependency inventory
