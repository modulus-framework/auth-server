# Tasks: Platform foundation

**Spec**: `spec.md` · **Plan**: `plan.md` · **Regenerated** 2026-11-20 from the accepted spec and plan; re-validate with `/speckit.tasks` if the spec changes. Conventions: `docs/quality/spec-conventions.md` (test before implementation, `[P]` = parallel-safe, each task keeps the build green).

## Phase 1 — Setup
- [x] T001 Create the solution (`Synvro.slnx`), `global.json`, `Directory.Build.props`, central package management, the building-block projects `Synvro.BuildingBlocks.{Domain,Application,Infrastructure,Organizations,Observability}`, the hosts `Synvro.Host.Web` and `Synvro.Host.Worker`, and `tests/Architecture.Tests` (no business module projects: this is the foundation). *Done-check:* `dotnet build` and `dotnet test tests/Architecture.Tests`
- [x] T002 [P] Add the shared contracts of the foundation: `Result<T>`/`Error` (Domain), `IClock`, `IOrganizationContext`/`OrganizationId` (Organizations), the integration event envelope and the module template used by later modules. *Done-check:* build

## Phase 3 — Requirements (ordered; each FR = test task then implementation task)
- [x] T003 [P] Test: AS-FND-01 `[FR-FND-001]`. *Done-check:* tests exist, tagged `FR=FR-FND-001`, and fail for the right reason
- [x] T004 Implement `FR-FND-001`: The system shall be a single solution with the module layout in F1 and arch-tests that fail the build on bo... *Done-check:* `dotnet test --filter "FR=FR-FND-001"` green
- [x] T005 [P] Test: AS-FND-02, AS-FND-03 `[FR-FND-002]`. *Done-check:* tests exist, tagged `FR=FR-FND-002`, and fail for the right reason
- [x] T006 Implement `FR-FND-002`: The system shall expose `/health/live`, `/health/ready` (checks PostgreSQL, Valkey, OpenBao, migrations) an... *Done-check:* `dotnet test --filter "FR=FR-FND-002"` green
- [x] T007 [P] Test: AS-FND-04 `[FR-FND-003]`. *Done-check:* tests exist, tagged `FR=FR-FND-003`, and fail for the right reason
- [x] T008 Implement `FR-FND-003`: All errors shall be RFC 9457 `application/problem+json` with stable `code`, `traceId`, `correlationId`. *Done-check:* `dotnet test --filter "FR=FR-FND-003"` green
- [x] T009 [P] Test: AS-FND-05 `[FR-FND-004]`. *Done-check:* tests exist, tagged `FR=FR-FND-004`, and fail for the right reason
- [x] T010 Implement `FR-FND-004`: Every request shall have a correlation id (accept `X-Correlation-Id` if well-formed, else generate), propag... *Done-check:* `dotnet test --filter "FR=FR-FND-004"` green
- [x] T011 [P] Test: AS-FND-06 `[FR-FND-005]`. *Done-check:* tests exist, tagged `FR=FR-FND-005`, and fail for the right reason
- [x] T012 Implement `FR-FND-005`: Configuration shall be layered (defaults → file → env → OpenBao), validated at startup (fail fast), no secr... *Done-check:* `dotnet test --filter "FR=FR-FND-005"` green
- [x] T013 [P] Test: AS-FND-07 `[FR-FND-006]`. *Done-check:* tests exist, tagged `FR=FR-FND-006`, and fail for the right reason
- [x] T014 Implement `FR-FND-006`: The pipeline shall provide behaviours: validation, authorization, organization-context, unit-of-work, audit, idemp... *Done-check:* `dotnet test --filter "FR=FR-FND-006"` green
- [x] T015 [P] Test: AS-FND-08, AS-FND-09 `[FR-FND-007]`. *Done-check:* tests exist, tagged `FR=FR-FND-007`, and fail for the right reason
- [x] T016 Implement `FR-FND-007`: The CI shall run build, unit/integration/arch/isolation tests, license gate, vuln scan, secret scan, SBOM, ... *Done-check:* `dotnet test --filter "FR=FR-FND-007"` green
- [x] T017 [P] Test: AS-FND-10 `[FR-FND-008]`. *Done-check:* tests exist, tagged `FR=FR-FND-008`, and fail for the right reason
- [x] T018 Implement `FR-FND-008`: `docker compose up` shall start PostgreSQL, Valkey, OpenBao (dev mode only in dev profile), the web host, w... *Done-check:* `dotnet test --filter "FR=FR-FND-008"` green

## Final phase — Hardening and checkpoint
- [x] T019 OpenAPI for this module complete in `contracts/openapi.yaml`; contract tests and breaking-change diff green
- [x] T020 Extend redaction canary corpus; verify audit and metrics for every privileged command *(done for the surfaces module 000 owns: canary corpus over error bodies, `/metrics` and logs; `/metrics` RED series on the internal listener. Module 000 has no privileged commands; later modules extend `RedactionCanaryTests.Corpus` and verify their own audit events)*
- [x] T021 Run `quickstart.md` end to end on a clean Compose stack (checkpoint)
- [x] T022 Update `docs/requirements/traceability.csv` status to verified and the dependency inventory

**Outbox dispatcher (2026-11-24, added after T022; Constitution V, ADR "transactional outbox").** `IIntegrationEventConsumer` (Application: consumer name, event type, `HandleAsync(EventMessage)`) and `OutboxDispatcher` + `OutboxDispatcherService` (Infrastructure, registered in the worker with `AddOutboxDispatcher`). It claims due `Pending` messages that a consumer subscribes to with `FOR UPDATE SKIP LOCKED` (several workers are safe), calls each subscribed consumer once (`core.consumed_events`, so a retry skips consumers that already succeeded), marks the message `Dispatched`, retries a failure with a growing delay (5 s doubling to 15 min) and dead-letters after 8 attempts, keeping only the error type name. Messages nobody subscribes to stay `Pending` (audit events, for example, until an audit consumer exists). Ordering is by creation time within one worker, not guaranteed across workers: consumers must be idempotent and order-tolerant. Tests: `OutboxDispatcherTests` (5, PostgreSQL: delivery with content, unsubscribed left alone, retry/backoff/dead letter, per-consumer idempotence, two racing workers). Before this nothing consumed the outbox, so no module could react to another module's event; the provisioning steps of modules 006, 013 and 007 build on it.


**Slice (2026-11-24): idempotency store.** `PostgresIdempotencyStore` backs `ICommandBus` idempotency (two tests). Dev stack: `APPLICATIONS_SECRET_PEPPER` and `Protocol:RequireHttps=false` added to Compose.

**Open (owner decision 2026-11-25):** FR-FND-005 mandatory key validation and key versioning (AS-FND-11). Not implemented.

**Slice (2026-11-25): mandatory and versioned keys (FR-FND-005, AS-FND-11; closes G-12).** The web host and worker stop at startup when a key they need is missing, not base64 or wrongly sized, naming the setting and not the value: `Mfa:SecretKey` (32 bytes, web), `Applications:SecretPepper` (at least 32, web), `Notifications:PayloadKey` (32) and `Notifications:RecipientSalt` (at least 16), both hosts; retired keys are checked the same way. The `setup-token` command needs none. Rotation: `Mfa:SecretKeyVersion`/`Mfa:RetiredSecretKeys:<v>`, `Applications:SecretPepperId`/`Applications:RetiredSecretPeppers:<id>`, and the existing notification payload-key settings. `HostStartupKeyTests` starts the real hosts as processes. **Open:** the Development in-memory signing keys (spec 9); a retired key that stored records still need but is no longer configured is only noticed when such a record is used; nothing re-seals old records, so a retired key must stay; keys are configuration values, not yet read from OpenBao.

**Slice (2026-11-25): Linux verification.** `HostStartupKeyTests` starts each host from its own build output: from the test folder the Worker lacked an assembly and crashed before it checked any key. `.gitattributes` keeps scripts and C# files at LF. CI has a `compose` job that runs the five stack checks (not yet run there). `.gitleaksignore` lists 6 reviewed false positives one by one. **Open:** a Production host accepts the published example keys (gap G-20, owner decision).

**Slice (2026-11-25): what a host refuses (FR-FND-005, AS-FND-12, AS-FND-13).** `StartupSecurity` refuses published development keys and credentials (allowed only with the setting and a localhost platform host) and a plain `OpenBao:Token` outside Development; in-memory signing keys need `Keys:AllowInMemorySigningKeys`. Tests: `StartupSecurityTests`, `HostStartupKeyTests` (real host processes). Closes G-20 and the spec 000 open question.

**Slice (2026-11-27): role passwords (FR-FND-005; part of gap G-31).** While the login roles are still to be created, the migrator refuses a missing, blank or placeholder password before it changes anything. Test: `RolePasswordTests` (a PostgreSQL server of its own). **Open:** the passwords of existing roles are not checked; the hosts do not refuse the published development database passwords.

**Slice (2026-11-27): existing roles (FR-FND-005, G-31; spec section 9).** Every migrator run signs in as the application roles with the published password and stops while one accepts it, or when that cannot be shown (`Database:AcceptUncheckedRolePasswords` for the latter only). Tests: `RolePasswordTests.Existing.cs`. This replaces the "Open" note above about existing roles; the hosts still do not refuse the published development passwords.

**Slice (2026-11-29): line ends of migration checksums (FR-FND-008, AS-FND-14; closes G-35, owner decision in spec section 9).** `SqlMigration.Checksum` hashes the script with LF line ends; `Matches` also accepts the recorded hash of the CRLF form. Tests failed first: `MigrationTests` and `MigrationLineEndTests` (real PostgreSQL). **Open:** not run against an existing database from an earlier build.

**Database login limits (FR-FND-009, owner decision 2026-12-01, gap G-39)**
- [x] T023 [P] Test: AS-FND-15, AS-FND-16, AS-FND-17 `[FR-FND-009]`, and the alert rules. *Done-check:* tests exist, tagged `FR=FR-FND-009`, and fail for the right reason
- [x] T024 Implement `FR-FND-009`: revoke the delete permissions (a migration per owning module), record and stamp platform administrator changes, report them (metric, alert rules). *Done-check:* `dotnet test --filter "FR=FR-FND-009"` and `promtool test rules` green
- [x] T025 Deployment, backup and gap documents: the production recovery condition and the accepted risk; Compose checks green

**Slice (2026-12-01): database login limits (FR-FND-009, AS-FND-15 to AS-FND-17).** Tests failed first (`DatabaseLoginLimitTests`, 28 cases; 16 failed, one of them because the test itself was too strict about cascades between protected tables, and was corrected). Revokes in core 0003, users 0012, applications 0009, protocol 0008; administrator record and stamp in platform 0003; `PlatformAdminWatch` in the Worker; `platform-admin-alerts.yml`. 2011 .NET tests pass in 14 projects; all ten Compose checks (the alert check now requires `PlatformAdminChanged` by mail, the erasure check two more refused statements), the rule tests, `check-all.ps1` and the licence gate pass. **Not covered:** reading and overwriting, an existing administrator taken over, role assignments (accepted risk, spec section 9). **Open before production:** point-in-time recovery out of the hosts' reach and a recorded restore drill.

**Slice (2026-12-19): the diff gate reports a response property that stops being required (FR-FND-007, AS-FND-09).** `OpenApiDiff.CompareResponse`; 2 tests in `OpenApiDiffTests`.

**Slice (2026-12-20): operational retention (FR-FND-010, AS-FND-18, owner decision).** `OperationalRetention` (Worker, at start and hourly) deletes finished outbox rows and ended sessions after 30 days; organizations migration `0011` (legal hold), audit `0008` (outbox, audit copy required), sessions `0006`. Tests: `OperationalRetentionTests` (3, real PostgreSQL). **Left:** `core.consumed_events`, `notify.deliveries` and `bff`-unrelated history are still kept for ever (NFR-DATA-001); the existing token retention does not check legal hold.

**Slice (2026-12-27): the diff gate reads the shapes of a generated document (FR-FND-007, AS-FND-09).** A type written as a list is compared, and a nullable `oneOf` is followed; 3 tests in `GeneratedDocumentDiffTests`.

**Slice (2026-12-31, AS-APP-37):** `IRequiresStepUpWhen` (step-up that depends on what a request changes) and `AuditDetails.Claims` (claim mapping names in the record). Test: `CommandPipelineTests`.
