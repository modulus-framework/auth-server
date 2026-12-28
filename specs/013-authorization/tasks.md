# Tasks: Authorization: RBAC and basic ABAC

**Spec**: `spec.md` · **Plan**: `plan.md` · **Regenerated** 2026-11-20 from the accepted spec and plan; re-validate with `/speckit.tasks` if the spec changes. Conventions: `docs/quality/spec-conventions.md` (test before implementation, `[P]` = parallel-safe, each task keeps the build green).

## Phase 1 — Setup
- [x] T001 Create module projects `Synvro.Modules.Authorization.{Contracts,Domain,Application,Infrastructure,Api}` from the module template and register in the host. *Done-check:* `dotnet build` and `dotnet test tests/Architecture.Tests`
- [x] T002 Add schema `authz` migration skeleton, application-role grants and RLS policy template. *Done-check:* migrations apply on a clean database
- [x] T003 [P] Add Contracts: commands/queries DTOs, integration events from `contracts/contracts.md`. *Done-check:* build

## Phase 2 — Foundational
- [x] T004 Test: RLS returns zero rows when `app.organization_id` is unset and rows of another organization are never visible. *Done-check:* `dotnet test --filter Category=Isolation`
- [x] T005 Implement entity configurations, repositories and organization-context interceptor wiring. *Done-check:* isolation test passes

## Phase 3 — Requirements (ordered; each FR = test task then implementation task)
- [~] T006 (AS-AZ-01, AS-AZ-02 at domain level; AS-AZ-11 open) [P] Test: AS-AZ-01, AS-AZ-02, AS-AZ-11 `[FR-AZ-001]`. *Done-check:* tests exist, tagged `FR=FR-AZ-001`, and fail for the right reason
- [~] T007 Implement `FR-AZ-001`: Roles, permissions, hierarchy, assignments (user/group, scoped organization/org/app), resolution API for token cla... *Done-check:* `dotnet test --filter "FR=FR-AZ-001"` green *(2026-12-28: token claims done; assignments scoped to a unit or application not built)*
- [x] T008 (AS-AZ-03, AS-AZ-04 domain and authorizer level; endpoints open) [P] Test: AS-AZ-03, AS-AZ-04 `[FR-AZ-002]`. *Done-check:* tests exist, tagged `FR=FR-AZ-002`, and fail for the right reason
- [x] T009 Implement `FR-AZ-002`: Control-plane authorization (admin catalogue, built-in roles, grant-ceiling rule) enforced in the applicati... *Done-check:* `dotnet test --filter "FR=FR-AZ-002"` green
- [x] T010 [P] Test: AS-AZ-05, AS-AZ-06, AS-AZ-07, AS-AZ-08 `[FR-AZ-003]`. *Done-check:* tests exist, tagged `FR=FR-AZ-003`, and fail for the right reason
- [x] T011 Implement `FR-AZ-003`: ABAC engine per F5: validated schema, deterministic evaluation, time budget, versioned lifecycle (draft/tes... *Done-check:* `dotnet test --filter "FR=FR-AZ-003"` green
- [x] T012 [P] Test: AS-AZ-09 `[FR-AZ-004]`. *Done-check:* tests exist, tagged `FR=FR-AZ-004`, and fail for the right reason
- [x] T013 Implement `FR-AZ-004`: `evaluate` API for resource servers, authenticated with client credentials and an `authz.evaluate` scope, r... *Done-check:* `dotnet test --filter "FR=FR-AZ-004"` green
- [x] T014 [P] Test: AS-AZ-10 `[FR-AZ-005]`. *Done-check:* tests exist, tagged `FR=FR-AZ-005`, and fail for the right reason
- [x] T015 Implement `FR-AZ-005`: Policies are organization-isolated, and no policy can reference another organization's attributes (validated at publish). *Done-check:* `dotnet test --filter "FR=FR-AZ-005"` green

## Open follow-ups (recorded 2026-11-22, after the first slice)
- [~] F01 Role and assignment commands (`CreateCustomRole`, `AssignRole`, `UnassignRole`) done and tested (unit + real Postgres: grant ceiling, last-owner rule, RLS, event and audit in one transaction). Open: HTTP endpoints (needs the Api project, F06), update/delete role, group subjects, unit/application scopes, GET role/assignment queries.
- [~] F02 Platform administrator bridge done 2026-11-22 (`IPlatformAdminRoleSource` in 002 Contracts, `PlatformAwareRoleDirectory`: platform-owner/admin direct, platform-security to security-admin, platform-auditor to auditor; only in the Platform Organization, only Active administrators, only `platform_admin` actors). Open: assign `organization-owner` to the first owner of each customer organization (`rbac-defaults` provisioning step).
- [ ] F03 AS-AZ-11: policy cache refreshed within 5 s after publish.
- [x] F04 Group-derived roles (needs module 005 `IGroupDirectory`); `IClaimsResolver` for module 007. *(2026-12-28: group roles and the claims resolver done)*
- [~] F05 Persisted decision log (module 015) replacing `StructuredLogDecisionLog`. *(2026-12-28: evaluate decisions are stored; control-plane decisions are only logged)*
- [x] F06 Api project, OpenAPI, endpoint Isolation tests, canary corpus (T016–T018).
- [x] F07 `FR-AZ-006` Application permissions: registered by an organization, held by custom roles. *(recorded 2026-12-28)*

## Final phase — Hardening and checkpoint
- [ ] T016 OpenAPI for this module complete in `contracts/openapi.yaml`; contract tests and breaking-change diff green
- [ ] T017 Add every new organization-scoped endpoint to `Isolation.Tests`
- [ ] T018 Extend redaction canary corpus; verify audit and metrics for every privileged command
- [ ] T019 Run `quickstart.md` end to end on a clean Compose stack (checkpoint)
- [ ] T020 Update `docs/requirements/traceability.csv` status to verified and the dependency inventory

**Slice (2026-12-26): policy storage and lifecycle (FR-AZ-003, FR-AZ-005; AS-AZ-07, AS-AZ-10).** Migration `0006`; `/admin/v1/organizations/{id}/policies` with versions, `:test`, `:publish`, `:rollback`; events `policy.published|rolled_back`; erasure. Tests: `PoliciesApiTests`. **Not built:** the `evaluate` API (T013), decision log, cache, reading a version back.

**Slice (2026-12-26): the policy engine (part of FR-AZ-003 and FR-AZ-005; AS-AZ-05, 06, 08, 10 at engine level).** `Domain/Policies.cs`: `PolicyDefinition.Parse` (the closed JSON form of `authorization-model.md`) and `PolicyEngine.Evaluate` (pure, limits, deny wins, organization guard). Tests: `PolicyEngineTests`. **Nothing calls it yet:** no storage, lifecycle (T011), admin or `evaluate` API (T013), decision log or cache.

**Slice (2026-11-22): admin API, first part.** `Synvro.Modules.Authorization.Api`: `POST/GET /admin/v1/organizations/{id}/roles`, `GET .../roles/{roleId}` (built-in roles from the catalogue with `builtIn: true`, custom roles from the organization, unpaged, at most 5000), and `PUT .../role-assignments` (replaces one user's organization roles as a set, built from the assign and unassign commands, so grant ceiling, step-up, audit and last-owner rule apply; the changes are separate transactions, additions first). `RoleQueries` (`role.read`) and `PostgresRoleQueryReader`. Tests `RolesApiTests` (FR-AZ-001, AS-AZ-01, AS-AZ-02) on PostgreSQL with the real RBAC authorizer. Open: role update and delete, scope and unit/application roles, group subjects, permissions, policies, `me/capabilities`.

**Slice (2026-11-22): client subjects.** `authz.role_assignments.subject_type` accepts `client` (migration 0002); `AssignRoleCommand`, `UnassignRoleCommand` and `PUT role-assignments` take a subject type (`user` or `client`); the role directory resolves roles by the actor type. Test in `RolesApiTests`.

**Slice (2026-11-22): role update and delete.** `PATCH /admin/v1/organizations/{id}/roles/{roleId}` (name and/or permissions, merge semantics; empty patch 422 `role.patch_empty`; name in use 409; unknown permission 422; grant ceiling on the resulting permissions) and `DELETE .../roles/{roleId}` (204; 409 `role.in_use` while any assignment or child role references it). Both need `role.manage` and step-up, are audited (`role.update`, `role.delete`) and publish `role.updated` and `role.deleted` (ids and field names only). Built-in roles are 409 `role.built_in_immutable`. Open: no `If-Match` yet (last write wins; `row_version` is bumped), the parent cannot be changed, and an assignment held by a user of another scope would also block deletion. Tests: `RolesApiTests` (PostgreSQL) and `RoleCommandTests` (ceiling, built-in, empty patch). Still open for 013: permissions endpoints, policies, `me/capabilities`, an atomic replace of assignments, paging for roles.

**Slice (2026-11-22): `me/capabilities`.** `GET /admin/v1/me/capabilities` (`CapabilityQueries`): role ids and effective permissions of the caller in the organization of the request (host), and `platform` (the same permissions) only for a platform administrator on the Platform Organization. No permission needed (own access only); no organization is looked up other than the request's, so a caller with roles in several organizations sees one per host. No `ETag` header yet. Test in `RolesApiTests`. Still open for 013: permissions endpoints, policies, atomic replace of assignments, paging for roles, capabilities across organizations (needs a cross-organization membership lookup).

**Slice (2026-11-23): gaps closed.** Role `PATCH` now needs `If-Match` (ETag = `row_version`; missing 422 `role.if_match_required`, stale 409 `role.stale_version`) and can set, change or remove the parent (`"parentRoleId": null` removes; cycles, depth over 5 and the grant ceiling apply to the new parent). `GET role` returns the ETag (custom roles only). `GET roles` is paged (`limit` up to 100, default 50, opaque `cursor`; built-in roles first, then custom roles by id; bad cursor 422). `PUT role-assignments` is now one command (`ReplaceRoleAssignmentsCommand`): one transaction, all or nothing, one audit event `role.assignments.replace` and the usual per-change events. `GET me/capabilities` returns a content-hash ETag. Tests in `RolesApiTests` (ETag, stale, parent, paging, atomic replace). Still open: capabilities across organizations (needs a cross-organization membership lookup and an owner decision on what a caller may learn about organizations of other hosts), permissions endpoints, policies.

**`user.invite` (2026-11-24).** New permission for organization-owner, organization-admin and security-admin (`PermissionCatalogue`, `permission-catalogue.md`); `RbacDomainTests` check the three roles, that auditor, unit-admin and platform-owner lack it, and that `user.create` does not imply it.

**Provisioning step `rbac-defaults` (2026-11-24).** `RbacDefaultsProvisioningConsumer` reports the step on `organization.created`. Built-in roles are resolved from the catalogue in code, not copied per organization, so nothing is seeded; if built-in roles are ever stored per organization, this consumer is where that goes.

**Finding (2026-11-25): no caller can use role assignment.** `role.assign` needs an organization role and step-up; the only real holder is the bootstrap `m2m` client (no step-up). See gap G-11 and the clarification in spec 002.

**Slice (2026-11-25): a service client is not the last owner.** `owner.last_owner` now counts holders other than clients, on unassign and replace; removing a client's ownership is always allowed. The finding above is fixed for the Platform Organization; tenants remain (gap G-11).

**Slice (2026-11-25): invited owner grant.** `IInvitedOwnerRolePort` makes the person accepting the owner invitation the first human `organization-owner`, inside the redemption transaction, with the audit record `organization.owner.accept`; it refuses when another user already holds the role. Tenants created from now on get an administrator this way (G-11).

**Slice (2026-11-25): owner removal counts only owners who can sign in (AS-AZ-12).** `OwnerRemovalRule` takes the ownership lock and asks module 004 which other holders are `Active`; before, a suspended second owner was enough to let the role be removed from the only usable one. `IRoleWriter.PersonHoldersAsync` replaces the count.

**Slice (2026-11-29): recovered owner (FR-RLM-009; spec 001 tasks R006).** `IInvitedOwnerRolePort.GrantRecoveredAsync` grants `organization-owner` beside existing owners, audited as `organization.owner.recovered`, in the caller's transaction.

**Slice (2026-12-01, spec 004 FR-USR-003, password change):** permission `user.require_password_change` for organization-owner, organization-admin and security-admin (AS-USR-41).

**Slice (2026-12-03): reading role assignments.** `GET .../role-assignments?subjectType&subjectId` (`role.read`), owner approved. Test in `RolesApiTests`. **Open:** no version check on `PUT`; an empty set is refused.

**Slice (2026-12-03): versioned saves (G-41).** `If-Match` required; tests tagged with the new scenario.
