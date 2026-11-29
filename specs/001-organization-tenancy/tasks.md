# Tasks: Organization and tenancy

**Spec**: `spec.md` · **Plan**: `plan.md` · **Regenerated** 2026-11-20 from the accepted spec and plan; re-validate with `/speckit.tasks` if the spec changes. Conventions: `docs/quality/spec-conventions.md` (test before implementation, `[P]` = parallel-safe, each task keeps the build green).

## Phase 1 — Setup
- [x] T001 Create module projects `Synvro.Modules.OrganizationTenancy.{Contracts,Domain,Application,Infrastructure,Api}` from the module template and register in the host. *Done-check:* `dotnet build` and `dotnet test tests/Architecture.Tests`
- [x] T002 Add schema `organizations` migration skeleton, application-role grants and RLS policy template. *Done-check:* migrations apply on a clean database
- [x] T003 [P] Add Contracts: commands/queries DTOs, integration events from `contracts/contracts.md`. *Done-check:* build

## Phase 2 — Foundational
- [x] T004 Test: RLS returns zero rows when `app.organization_id` is unset and rows of another organization are never visible. *Done-check:* `dotnet test --filter Category=Isolation`
- [x] T005 Implement entity configurations, repositories and organization-context interceptor wiring. *(Done with Npgsql repositories and `NpgsqlUnitOfWork` setting `app.organization_id` per transaction, per ADR-002 constraint 2; no EF entity configurations are needed yet. `PlatformScope`, `OutboxAuditWriter`, `PostgresEventOutbox` and the context accessor are in `BuildingBlocks.Infrastructure/Persistence`.)* *Done-check:* isolation test passes

## Phase 3 — Requirements (ordered; each FR = test task then implementation task)
- [x] T006 [P] Test: AS-RLM-01, AS-RLM-02 `[FR-RLM-001]`. *Done-check:* tests exist, tagged `FR=FR-RLM-001`, and fail for the right reason
- [x] T007 Implement `FR-RLM-001`: Create organization with `name`, `slug` (`^[a-z][a-z0-9-]{2,30}[a-z0-9]$`), hostname, template of default policies... *Done-check:* `dotnet test --filter "FR=FR-RLM-001"` green
- [x] T008 [P] Test: AS-RLM-03, AS-RLM-04 `[FR-RLM-002]`. *Done-check:* tests exist, tagged `FR=FR-RLM-002`, and fail for the right reason
- [x] T009 Implement `FR-RLM-002`: *(saga in `Application/Provisioning`: `hostname` and `issuer` done at creation; modules 006/013/... report steps through `CompleteProvisioningStepCommand`; Active only when all steps are Done; 3 attempts, then compensation: `organization.provisioning_failed` + rows removed. The event consumer wiring (outbox dispatcher) comes with the messaging module.)* Provisioning shall be an idempotent saga (create rows → keys → defaults → roles → verify → Active) with com... *Done-check:* `dotnet test --filter "FR=FR-RLM-002"` green
- [x] T010 [P] Test: AS-RLM-05, AS-RLM-06, AS-RLM-07 `[FR-RLM-003]`. *Done-check:* tests exist, tagged `FR=FR-RLM-003`, and fail for the right reason
- [x] T011 Implement `FR-RLM-003`: *(`TransitionOrganizationCommand` with reason, step-up hook `IRequiresStepUp`/`IStepUpVerifier` (deny by default until module 010), platform permissions per action, status_changed event, resolver invalidation; `PurgeOrganizationCommand` + `OrganizationPurgeJob` for the hard delete with tombstone. Pending: Valkey cross-instance invalidation (5 s TTL bounds it), session/token revocation by consumers of `organization.status_changed`, scheduling the purge job in the host.)* Lifecycle transitions per F3, each requiring a reason and step-up, each audited, each triggering session/to... *Done-check:* `dotnet test --filter "FR=FR-RLM-003"` green
- [x] T012 [P] Test: AS-RLM-08, AS-RLM-09, AS-RLM-14 `[FR-RLM-004]`. *(AS-RLM-08 and AS-RLM-09 done in `ResolutionTests` and `ResolutionIntegrationTests`; AS-RLM-14 is covered by `Isolation.Tests/ApiIsolationTests` and `OrganizationTenancy.Tests/QueryTests`.)* *Done-check:* tests exist, tagged `FR=FR-RLM-004`, and fail for the right reason
- [x] T013 Implement `FR-RLM-004`: Organization resolution per F2, with negative-lookup caching, unknown host `421`, non-Active refusal. *Done-check:* `dotnet test --filter "FR=FR-RLM-004"` green
- [x] T014 [P] Test: AS-RLM-10 `[FR-RLM-005]`. *Done-check:* tests exist, tagged `FR=FR-RLM-005`, and fail for the right reason
- [x] T015 Implement `FR-RLM-005`: *(`Application/Settings`: settings document with schema version, `PlatformCeilings` (proposed values, configurable), If-Match = row version (409 when stale), changed-field names only in `organization.settings_changed`, secret-looking keys in `email` refused. The before/after diff in the audit record needs a details field on `AuditRecord`: design with module 015, as for the audit target id.)* Per-organization settings (password, MFA, session, registration, recovery, allowed origins, issuer, email) with sc... *Done-check:* `dotnet test --filter "FR=FR-RLM-005"` green
- [x] T016 [P] Test: AS-RLM-11 `[FR-RLM-006]`. *Done-check:* tests exist, tagged `FR=FR-RLM-006`, and fail for the right reason
- [x] T017 Implement `FR-RLM-006`: *(`Application/Config`: export of organization + settings, other modules add sections through `IConfigSectionExporter`; import always creates a NEW organization, dry-run returns path-only diff; secret-like keys refused in both directions; JSON only: YAML needs a library and an inventory entry, so it is deferred to the API task.)* Export/import of organization configuration as a versioned JSON/YAML document (no secrets, no users by default), w... *Done-check:* `dotnet test --filter "FR=FR-RLM-006"` green
- [x] T018 [P] Test: AS-RLM-12 `[FR-RLM-007]`. *Done-check:* tests exist, tagged `FR=FR-RLM-007`, and fail for the right reason
- [x] T019 Implement `FR-RLM-007`: *(`OrganizationStatisticsReader` aggregates counters from `IOrganizationStatisticsContributor` (BuildingBlocks.Application) for the current organization only; permission `organization.read`; modules add contributors as they land.)* Organization statistics read model. *Done-check:* `dotnet test --filter "FR=FR-RLM-007"` green
- [x] T020 [P] Test: AS-RLM-13 `[FR-RLM-008]`. *Done-check:* tests exist, tagged `FR=FR-RLM-008`, and fail for the right reason
- [x] T021 Implement `FR-RLM-008`: *(`Application/ReservedSlugs`: replace list, owner-only permission `platform.reserved_slugs.manage` + step-up + audit; the 14 platform slugs are protected and cannot be removed or made temporary (architect decision, security).)* Reserved slug list (platform, admin, api, auth, www, static, health, scim, saml, …) is configurable by plat... *Done-check:* `dotnet test --filter "FR=FR-RLM-008"` green

## Final phase — Hardening and checkpoint
- [x] T022 *(route-level contract test compares the 16 operations of `openapi.yaml` with the mapped endpoints in both directions; the contract file itself was not changed, so the breaking-change diff has nothing to flag; the repository has no git base to diff against. Schema-level response validation is still open.)* OpenAPI for this module complete in `contracts/openapi.yaml`; contract tests and breaking-change diff green
- [x] T023 *(`Isolation.Tests/ApiIsolationTests`: real stack, 404 for foreign ids on settings, rename, get, export; AS-RLM-14 now covered.)* Add every new organization-scoped endpoint to `Isolation.Tests`
- [x] T024 *(done: `synvro.commands.total{command,outcome}` counter in the pipeline, audit/permission coverage test over every command, canary secrets through settings and import never reach responses, events, audit or storage. Still open: audit target id and before/after diff, with module 015.)* Extend redaction canary corpus; verify audit and metrics for every privileged command *(note: audit records of platform commands currently carry no target organization id; design the target field with module 015)*
- [ ] T025 *(blocked: steps 1, 2 and 4 need the platform organization and admin identity (module 002) and OIDC discovery/token endpoints (module 007). Verified so far: `scripts/compose-smoke.sh` passes with the module migrations and routes; step 3 (unknown host 421) is part of it.)* Run `quickstart.md` end to end on a clean Compose stack (checkpoint)
- [ ] T026 *(rows whose requirements are all FR-RLM-* are now `implemented`; they become `verified` when T025 passes; no new dependencies were added by this module.)* Update `docs/requirements/traceability.csv` status to verified and the dependency inventory

**Lister slice.** `IOrganizationLister` (Contracts) and `PostgresOrganizationLister`: ids of all organizations as `synvro_platform` in a READ ONLY transaction, for background jobs (first user: the retention job of module 007).

**Invitation lifetime setting (2026-11-24).** `settings.registration.invitationLifetimeDays` (integer 1 to 7, optional, default 7) is validated by `SettingsValidator` and read by module 004 through `IOrganizationInvitationPolicy` (Contracts). Tests: `SettingsTests`.

**Provisioning inbox (2026-11-24, FR-RLM-002).** `ProvisioningStepConsumer` subscribes to `organization.provisioning_step_completed` and runs `CompleteProvisioningStepCommand` as the system actor; the organization goes `Active` only when every step is done. `ProvisioningViaOutboxTests` (real PostgreSQL and OpenBao): creating an organization, then draining the outbox, leaves `keys`, `rbac-defaults` and `notifications-defaults` Done and `console-client` Pending (still `Provisioning`, not served); reporting `console-client` makes it `Active`; with OpenBao down the keys step is retried and the organization never becomes Active without keys (AS-RLM-03). **Open:** `console-client` has no reporter (see 007/008 and 002 T009).

**Slice (2026-11-24): `console-client` step for tenants.** Reported by module 008 (see its tasks.md), so tenant organizations now reach `Active` through the outbox in the same way as the platform organization.

**Contract fix (2026-11-24).** `OrganizationCreate` in `contracts/openapi.yaml` named the host field `hostname`, but the code, the `Organization` response schema and every test use `primaryHostname`; with `hostname` the API answered 422 `organization.hostname_invalid`. The contract now says `primaryHostname`. `template` and `ownerEmail` are in the schema but not implemented. Found by `scripts/compose-tenant-check.sh`.

**Slice (2026-11-25): unbuilt create fields are refused.** `POST /admin/v1/organizations` accepted `ownerEmail` and `template` with 202 and dropped them. Both now give 422 `organization.field_not_supported` until built. `[NEEDS CLARIFICATION]` before building them: what `ownerEmail` does (invite the first owner, with which role?) and which templates of default policies FR-RLM-001 means (gap G-08).

**Owner decision 2026-11-25 (FR-RLM-001 `ownerEmail`, AS-RLM-15, AS-RLM-16):** implemented the same day, see the owner invitation slice below.

**Slice (2026-11-25): tenant owner invitation (FR-RLM-001, AS-RLM-15, AS-RLM-16; closes the open item above and G-11 for new tenants).** `ownerEmail` is mandatory on create and on a real import (not for the Platform Organization). Migration `0003_owner_invitations.sql` (`organizations.owner_invitations`, RLS; the application role may only record the acceptance). `PUT .../owner-invitation` and `POST .../owner-invitation:resend` (`organization.create`, audited, event `organization.owner_invitation_requested` with the id only) while nobody accepted and the organization is Provisioning or Active. Each gives a new request id, so earlier links are dead when the command commits. `IOrganizationOwnerInvitations` is the contract for module 004. The address is erased on acceptance and is in no event, audit record or response. Tests: `OwnerInvitationTests` (unit), `OwnerInvitationEndToEndTests` (6, real PostgreSQL), `scripts/compose-tenant-check.sh` (passed on Docker Desktop, 2026-11-25). **Open:** organizations created before this change have no owner record (resend and replace answer 404; the upgrade procedure, G-14, must cover them); recovery of a lost owner (spec 9). **Owner decisions, 2026-11-25:** replacing the address needs step-up, resending and creation do not (done, test in `OwnerInvitationTests`); the contract shapes are accepted; older organizations wait for the upgrade (G-14).

**Slice (2026-11-25): `settings.registration.selfRegistration`** (boolean, default off, never for the Platform Organization), read by module 004 through `IOrganizationRegistrationPolicy`.

**Fix (2026-11-25, AS-RLM-17):** the Platform Organization could be suspended, archived or deleted by any platform administrator with step-up, which would have locked the installation out. Now 409 `organization.platform_protected`. Found while testing the Console.

**Open (found 2026-11-26, gap G-26):** FR-RLM-005 stores and validates every setting, but only `mfa.required`, `registration.selfRegistration` and `registration.invitationLifetimeDays` are read by anything.

**Slice (2026-11-26):** `password.minLength` is enforced (spec 004, AS-USR-23); the default platform ceiling is 12, was 10, and no configuration lets less than 12 be stored. This narrows the "Open" note on G-26 above.

**Slice (2026-11-26):** `session.absoluteLifetimeMinutes` is enforced (spec 011, AS-SES-18, AS-SES-19). Still stored and read by nothing: `allowedOrigins`, `recovery`, `email`, `issuer`.

**Slice (2026-11-29): settings nothing enforces are refused (FR-RLM-005, AS-RLM-18; gap G-26).** `SettingsValidator` accepts only enforced names and the values that choose nothing; `OrganizationSettingsDto.Unknown` keeps unrecognised parts of a received document so that they are refused. The earlier origin-syntax check was removed with the setting; it must return, no wildcards, with `allowedOrigins`. **Open:** `allowedOrigins`, `recovery`, `email` and `issuer` themselves.

## Owner recovery (FR-RLM-009, accepted 2026-11-29)
Ordered; each starts with its failing tests.
- [x] R001 Domain state machine and its rules (`Domain/OwnerRecovery.cs`; the parts of AS-RLM-19, 21, 23, 24, 25 and 26 that need no storage; `OwnerRecoveryDomainTests`, 22 cases, 21 of which failed against an empty stub). **Nothing can use it yet:** no storage, command or endpoint
- [ ] R002 Contract in `openapi.yaml` (own commit), permission catalogue and `PermissionCatalogue.cs`
- [ ] R003 Migration `owner_recoveries` with RLS, repository, one open recovery (AS-RLM-22)
- [ ] R004 Request, approve and cancel commands with step-up and audit in both trails (AS-RLM-19..22, 24, 27, 28; isolation tests)
- [ ] R005 Worker: expiry, end on state change; notices to owners at request time (AS-RLM-23, 25; module 003 templates)
- [ ] R006 Send and accept the invitation (AS-RLM-23, 24, 26, 28). **Blocked by Q9** (spec section 9)
- [ ] R007 Plan check: a new owner can remove or suspend an earlier owner with the existing operations (Q3)
- [ ] R008 Compose check, runbook (how the claimant's identity is checked), G-11 and traceability
