# Tasks: Units and groups

**Spec**: `spec.md` · **Plan**: `plan.md` · **Regenerated** 2026-11-20 from the accepted spec and plan; re-validate with `/speckit.tasks` if the spec changes. Conventions: `docs/quality/spec-conventions.md` (test before implementation, `[P]` = parallel-safe, each task keeps the build green).

## Phase 1 — Setup
- [ ] T001 Create module projects `Synvro.Modules.UnitsGroups.{Contracts,Domain,Application,Infrastructure,Api}` from the module template and register in the host. *Done-check:* `dotnet build` and `dotnet test tests/Architecture.Tests`
- [ ] T002 Add schema `units` migration skeleton, application-role grants and RLS policy template. *Done-check:* migrations apply on a clean database
- [ ] T003 [P] Add Contracts: commands/queries DTOs, integration events from `contracts/contracts.md`. *Done-check:* build

## Phase 2 — Foundational
- [ ] T004 Test: RLS returns zero rows when `app.organization_id` is unset and rows of another organization are never visible. *Done-check:* `dotnet test --filter Category=Isolation`
- [ ] T005 Implement entity configurations, repositories and organization-context interceptor wiring. *Done-check:* isolation test passes

## Phase 3 — Requirements (ordered; each FR = test task then implementation task)
- [ ] T006 [P] Test: AS-ORG-01, AS-ORG-02, AS-ORG-08 `[FR-ORG-001]`. *Done-check:* tests exist, tagged `FR=FR-ORG-001`, and fail for the right reason
- [ ] T007 Implement `FR-ORG-001`: CRUD units with parent hierarchy (max depth 5 **(proposed)**, acyclic), status, unit administrators. *Done-check:* `dotnet test --filter "FR=FR-ORG-001"` green
- [ ] T008 [P] Test: AS-ORG-03, AS-ORG-04 `[FR-ORG-002]`. *Done-check:* tests exist, tagged `FR=FR-ORG-002`, and fail for the right reason
- [ ] T009 Implement `FR-ORG-002`: Membership with roles, invitations (email, single-use, expiring, bound to email), removal. A user may belon... *Done-check:* `dotnet test --filter "FR=FR-ORG-002"` green
- [ ] T010 [P] Test: AS-ORG-05 `[FR-ORG-003]`. *Done-check:* tests exist, tagged `FR=FR-ORG-003`, and fail for the right reason
- [ ] T011 Implement `FR-ORG-003`: Groups (organization- or unit-scoped), nested groups when enabled in organization settings (cycle prevention, depth ≤ 5), ... *Done-check:* `dotnet test --filter "FR=FR-ORG-003"` green
- [ ] T012 [P] Test: AS-ORG-06 `[FR-ORG-004]`. *Done-check:* tests exist, tagged `FR=FR-ORG-004`, and fail for the right reason
- [ ] T013 Implement `FR-ORG-004`: Group-based role and application assignment. *Done-check:* `dotnet test --filter "FR=FR-ORG-004"` green
- [ ] T014 [P] Test: AS-ORG-07 `[FR-ORG-005]`. *Done-check:* tests exist, tagged `FR=FR-ORG-005`, and fail for the right reason
- [ ] T015 Implement `FR-ORG-005`: Unit-level security policies (stricter MFA, allowed auth methods) that can only **tighten** organization p... *Done-check:* `dotnet test --filter "FR=FR-ORG-005"` green

## Final phase — Hardening and checkpoint
- [ ] T016 OpenAPI for this module complete in `contracts/openapi.yaml`; contract tests and breaking-change diff green
- [ ] T017 Add every new organization-scoped endpoint to `Isolation.Tests`
- [ ] T018 Extend redaction canary corpus; verify audit and metrics for every privileged command
- [ ] T019 Run `quickstart.md` end to end on a clean Compose stack (checkpoint)
- [ ] T020 Update `docs/requirements/traceability.csv` status to verified and the dependency inventory
