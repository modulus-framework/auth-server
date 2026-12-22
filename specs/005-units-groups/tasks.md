# Tasks: Units and groups

**Spec**: `spec.md` · **Plan**: `plan.md` · **Regenerated** 2026-11-20 from the accepted spec and plan; re-validate with `/speckit.tasks` if the spec changes. Conventions: `docs/quality/spec-conventions.md` (test before implementation, `[P]` = parallel-safe, each task keeps the build green).

## Phase 1 — Setup
- [~] T001 (Domain, Application and Infrastructure projects, 2026-12-22; Contracts and Api come with the code that needs them) Create module projects `Synvro.Modules.UnitsGroups.{Contracts,Domain,Application,Infrastructure,Api}` from the module template and register in the host. *Done-check:* `dotnet build` and `dotnet test tests/Architecture.Tests`
- [x] T002 (done 2026-12-22, migration `0001_units.sql`) Add schema `units` migration skeleton, application-role grants and RLS policy template. *Done-check:* migrations apply on a clean database
- [ ] T003 [P] Add Contracts: commands/queries DTOs, integration events from `contracts/contracts.md`. *Done-check:* build

## Phase 2 — Foundational
- [x] T004 (done 2026-12-22, `UnitsIntegrationTests`) Test: RLS returns zero rows when `app.organization_id` is unset and rows of another organization are never visible. *Done-check:* `dotnet test --filter Category=Isolation`
- [x] T005 (done 2026-12-22, `PostgresUnitStore`) Implement entity configurations, repositories and organization-context interceptor wiring. *Done-check:* isolation test passes

## Phase 3 — Requirements (ordered; each FR = test task then implementation task)
- [~] T006 (AS-ORG-01 as domain tests; AS-ORG-02 and AS-ORG-08 need the API) [P] Test: AS-ORG-01, AS-ORG-02, AS-ORG-08 `[FR-ORG-001]`. *Done-check:* tests exist, tagged `FR=FR-ORG-001`, and fail for the right reason
- [~] T007 (domain rules, store, create and patch commands, queries and the HTTP API; no administrators, no delete) Implement `FR-ORG-001`: CRUD units with parent hierarchy (max depth 5 **(proposed)**, acyclic), status, unit administrators. *Done-check:* `dotnet test --filter "FR=FR-ORG-001"` green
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

## Slice notes
**2026-12-22, first slice (owner: "choose for me", unit tree rules).** `Synvro.Modules.UnitsGroups.Domain` and `tests/UnitsGroups.Tests` (11 tests, FR-ORG-001, AS-ORG-01): the `Unit` value (root is level 1, path of ids, name trimmed to 1 to 100 characters without control characters), create root and child, move under another unit or to the root (a cycle is refused, the deepest level of the moved subtree must stay at or above 5), rename, disable and enable (nothing is added or moved below a disabled unit). **Decided, the spec said "proposed":** maximum depth 5 stays. Error codes: `unit.too_deep`, `unit.cycle`, `unit.disabled`, `unit.name_invalid`. **Not built:** the schema and migration, store, commands and audit, the API and its isolation tests, unit administrators, deletion strategies (AS-ORG-08), and everything of FR-ORG-002 to 005.

**2026-12-22, second slice (the data and the commands).** Migration `0001_units.sql` (`units.units`: tree columns, `policy_jsonb`, `row_version`; unique sibling name ignoring case, roots included; RLS with FORCE, `platform_scope`, `erasing`, `no_new_data`), `PostgresUnitStore` (a move rewrites path and depth of the whole subtree in one statement), commands `CreateUnitCommand`, `RenameUnitCommand`, `MoveUnitCommand` and `SetUnitStatusCommand` with permissions `unit.create` and `unit.update` and audit actions `unit.create`, `unit.rename`, `unit.move`, `unit.disable`, `unit.enable` in the command's transaction, an erasure step `units` (the data step list in `ErasureStepNames` and the Worker have it, the Migrator runs the migration), seed row in the erasure tests. Error codes added: `unit.not_found` (also for a unit of another organization), `unit.name_taken`. Tests: 7 in `Isolation.Tests/UnitsIntegrationTests` on PostgreSQL (hierarchy to level 5, name uniqueness, cycle and too-deep moves change nothing, subtree rewrite, another organization sees and changes nothing, audit, refusal without the permission), audit-target cases in `Host.Web.Tests`. Mutation: a wrong subtree height fails the move test. **Not built:** queries and the HTTP API (T016, contract part), the module is not registered in the web host (nothing serves it yet), unit administrators, `unit.delete` and the deletion strategies (AS-ORG-08), `If-Match` on units, everything of FR-ORG-002 to 005.

**2026-12-22, third slice (the admin API for units).** `Synvro.Modules.UnitsGroups.Api`: `POST`, `GET` (list by cursor, one with `ETag`) and `PATCH` (`If-Match`) on `/admin/v1/organizations/{organizationId}/units`, registered in the web host. **Changed from the second slice:** rename, move and status are one `PatchUnitCommand`, atomic, version-checked, audited as `unit.rename`, `unit.move`, `unit.disable`, `unit.enable` when a request changes one thing and `unit.update` when it changes several (the separate commands were never served). New error codes: `unit.stale_version` (409), `unit.if_match_required` and `unit.patch_empty` (422), `unit.patch_invalid` (422). Contract: `UnitPatch`, `Unit.depth` (`contract-changes.md`, gate OK). Tests: 5 over HTTP on PostgreSQL (`UnitsApiTests`: create and read, a sixth level is 422, paging, `If-Match` rules and all-or-nothing, another organization, 403 without the permission), the 7 command tests adapted. **Not built:** `deleteUnit` and its strategies (AS-ORG-08), unit administrators and their scoped reads (AS-ORG-02 for unit admins), a Console screen, everything of FR-ORG-002 to 005.
