# Feature Specification: Platform foundation

**Spec ID**: `000-platform-foundation`  
**Release**: R1  
**Status**: Accepted, implementation-ready  
**BRS sources**: §6.3, §6.5, §7, §16, SEC-011, SEC-012  
**Depends on**: none  
**Last updated**: 2026-11-20

> Behaviour and constraints only; implementation lives in `plan.md`. Terms follow `docs/requirements/glossary.md`; state names follow `docs/architecture/state-machines.md`.

## 1. Purpose and boundary
Solution layout, module template, shared building blocks (Result, domain events, pipeline behaviours, outbox, clock, redaction), CI/CD gates, Docker Compose, configuration, observability baseline, error model and API conventions. Owns no business data.

- **Owns:** `core` (transactional outbox, consumed-event bookkeeping) and `quartz` (job store) schemas; no business schema.
- **Does not own:** anything assigned to another module in `docs/architecture/modules-and-boundaries.md`.

## 2. User stories
### US1 — Developer adds a module without breaking boundaries (P0)
As a developer, I want a module template with enforced boundaries so that new modules cannot couple to each other's internals.
**Independent test:** demonstrable on its own via `quickstart.md` step 1.

### US2 — Operator starts the stack (P0)
As an operator, I want one command to start every dependency with migrations applied so that I can run Synvro locally and on a single VPS.
**Independent test:** demonstrable on its own via `quickstart.md` step 2.

## 3. Functional requirements
Format: `FR-id` — requirement `⇢ BRS reference`.

- **FR-FND-001** The system shall be a single solution with the module layout in F1 and arch-tests that fail the build on boundary violation. ⇢ §7.1, 7.3, 6.5
- **FR-FND-002** The system shall expose `/health/live`, `/health/ready` (checks PostgreSQL, Valkey, OpenBao, migrations) and shall drain gracefully on SIGTERM (stop accepting, finish in-flight ≤ 30 s). ⇢ §6.3
- **FR-FND-003** All errors shall be RFC 9457 `application/problem+json` with stable `code`, `traceId`, `correlationId`. ⇢ §5.20
- **FR-FND-004** Every request shall have a correlation id (accept `X-Correlation-Id` if well-formed, else generate; well-formed = 8-64 characters of `A-Za-z0-9._-` that do not look like a JWT, so a token sent in this header is never echoed or logged), propagated to logs, traces, audit, outbound webhooks. ⇢ §5.20, 5.17
- **FR-FND-005** Configuration shall be layered (defaults → file → env → OpenBao), validated at startup (fail fast), no secrets in files. *(Owner decision 2026-11-25)* A host refuses to start when a cryptographic key it needs is missing, not decodable, of the wrong size or otherwise unusable, including `Mfa:SecretKey`, `Notifications:PayloadKey`, `Notifications:RecipientSalt` and the client-secret pepper. The error names the setting and never its value. No default, fallback or generated key is used outside Development, and Development uses only explicitly provisioned development keys. Production takes keys from managed secrets, preferably OpenBao. Keys that protect stored data are versioned, so rotating them leaves existing records readable. *(architect decision, 2026-11-25, delegated by the owner)* A host also refuses to start: (a) when any setting holds a key or credential published in this repository for the development stack, unless `Security:AllowPublishedDevelopmentKeys` is `true` **and** `Platform:Hostname` is `localhost` or ends in `.localhost`; (b) outside Development, when `OpenBao:Token` is set: services sign in with AppRole; (c) in Development without `OpenBao:Address`, unless `Keys:AllowInMemorySigningKeys` is `true` (signing keys are then generated in memory and lost on restart; no other environment can use them). ⇢ §6.5, 5.14
- **FR-FND-006** The pipeline shall provide behaviours: validation, authorization, organization-context, unit-of-work, audit, idempotency. ⇢ §7.2
- **FR-FND-007** The CI shall run build, unit/integration/arch/isolation tests, license gate, vuln scan, secret scan, SBOM, OpenAPI lint and breaking-change diff. ⇢ §6.5, 13.1 *(also ⇢ SEC-010)*
- **FR-FND-008** `docker compose up` shall start PostgreSQL, Valkey, OpenBao (dev mode only in dev profile), the web host, worker and an OTel collector, then run migrations. ⇢ §7.4
- **FR-FND-009** *(owner decision 2026-12-01, gap G-39)* The identity the hosts use for ordinary work, including its platform role, shall hold no permission to delete accounts, e-mail addresses, password credentials, applications, application credentials, protocol clients or scopes, or consumed-event records. The database shall record in the platform's trail every platform administrator created and every change of its role, status or user, independently of the host, and recent changes shall be reported to monitoring. This does not stop that identity from reading or overwriting data (accepted risk, section 9). ⇢ SEC-011
- **FR-FND-010** *(owner decision 2026-12-20)* Rows nothing needs any more are deleted by the Worker: delivered and discarded outbox events, and sign-in sessions that ended, each 30 days after by default (`Retention:OutboxDays`, `Retention:EndedSessionDays`, `Retention:Enabled`). Pending and dead-lettered events, audit records that are not in the audit store, and everything of an organization under legal hold stay; the database holds these limits for the `synvro_retention` role. ⇢ NFR-DATA-001, BRS §9.3

## 4. Acceptance scenarios (Given / When / Then)
Every FR is referenced by at least one scenario (enforced by `scripts/check-spec-completeness.ps1`). Each becomes an automated test, tagged with its FR id, before implementation (Constitution VI).

- AS-FND-01 [FR-FND-001] Given a module project that references another module's Domain assembly, when the architecture tests run, then the build fails naming the offending reference.
- AS-FND-02 [FR-FND-002] Given all dependencies up, when GET /health/ready, then 200 and each component reported; given PostgreSQL stopped, then 503 identifies postgres as failing while /health/live stays 200.
- AS-FND-03 [FR-FND-002] Given a request in flight and SIGTERM sent, when the host shuts down, then the request completes, new requests are refused, and the process exits within 30 s.
- AS-FND-04 [FR-FND-003] Given any failing request, when the response is inspected, then it is application/problem+json with stable code, traceId and correlationId and no stack trace.
- AS-FND-05 [FR-FND-004] Given a request with a malformed X-Correlation-Id, when processed, then a new id is generated and appears in logs, traces, audit and outbound webhook headers.
- AS-FND-06 [FR-FND-005] Given a required setting missing or invalid, when the host starts, then it fails fast with a message naming the setting and exposes no secret values.
- AS-FND-11 [FR-FND-005] Given each mandatory key missing, malformed or wrongly sized in turn, when a host that needs it starts, then startup fails naming that setting without its value; given a new current key version with the old one retained, then data sealed under the old one still opens.
- AS-FND-12 [FR-FND-005] Given any setting that holds a published development key or credential, when a host starts without both the development allowance and a localhost platform host name, then startup fails naming the setting without its value; with both, it starts.
- AS-FND-13 [FR-FND-005] Given a plain OpenBao token outside Development, or a Development web host without OpenBao and without the in-memory allowance, when the host starts, then startup fails naming the setting.
- AS-FND-07 [FR-FND-006] Given a command that fails validation, when dispatched, then no transaction opens and no audit event is written; given a command that throws after validation, then the transaction rolls back including the audit row.
- AS-FND-08 [FR-FND-007] Given a PR adding a dependency not in the license allow-list, when CI runs, then the license gate fails.
- AS-FND-09 [FR-FND-007] Given a PR that removes a field from an OpenAPI response, when CI runs, then the breaking-change check fails.
- AS-FND-14 [FR-FND-008] Given a database migrated by a build whose scripts had CRLF (or LF) line ends, when a build with the other kind migrates it, then it goes on and the recorded checksums stay as they are; a script that differs in anything else is still refused.
- AS-FND-10 [FR-FND-008] Given a clean checkout, when `docker compose up`, then PostgreSQL, Valkey, OpenBao (dev profile), web host, worker and OTel collector start and migrations complete.

- AS-FND-15 [FR-FND-009] Given the hosts' database identity, in either role, when it deletes an account, an e-mail address, a password credential, an application or its credential, a protocol client or scope, or a consumed-event record, then it is refused, and no foreign key deletes any of them as a side effect; the erasing identity keeps its permission.
- AS-FND-16 [FR-FND-009] Given the hosts' database identity, when a platform administrator is created, or its role, status or user changed, by SQL alone, then the platform's trail has a record of it and the database has stamped the time; that identity cannot write or clear the time, and a write that changes none of the three is not recorded.
- AS-FND-17 [FR-FND-009] Given a platform administrator changed in the last 7 days, when the worker looks, then it reports the number of such administrators to monitoring, and zero once the 7 days have passed.
- AS-FND-18 [FR-FND-010] Given delivered, discarded, pending and dead-lettered outbox events, old and recent, one of an organization under legal hold and one audit event missing from the audit store, when the retention job runs, then only the old delivered and discarded ones outside those two are deleted; the retention role cannot delete a pending event or read a payload.

## 5. Non-functional requirements
Applicable (see `docs/requirements/nfr-catalogue.md`): NFR-SEC-001, NFR-SEC-003, NFR-SEC-004, NFR-OBS-001, NFR-MAINT-001, NFR-MAINT-001, NFR-LIC-001.

## 6. Security and abuse cases
| Abuse case | Description | Primary controls |
|---|---|---|
| AB-19 | Tenant resource exhaustion (noisy neighbor) | Per-organization rate and quota limits, bounded queries, job fairness |
| AB-20 | Supply-chain compromise | Pinned versions, lock files, signed images, SBOM, license/vuln gate, reproducible builds target |

## 7. Edge cases and design notes
- boundary violation fails arch test; readiness flips unready when PostgreSQL is stopped; SIGTERM during request completes it.

## 8. Out of scope
- Capabilities assigned to other modules, and R2/R3 items listed in `docs/requirements/release-roadmap.md`.

## 9. Open questions
- **Decided 2026-11-29 (owner), line ends of migration scripts** (gap G-35): the checksum ignores line ends (CRLF counts as LF), and a recorded checksum of either form is accepted and not rewritten. A migrator built before this change still refuses a database that a newer one first migrated, if its own checkout has CRLF line ends.
- **Decided 2026-11-27 (owner), database roles that already exist** (gap G-31): on every run the migrator tries to sign in as `synvro_app` and `synvro_retention` with the published password `change-me`, and stops, changing nothing, if one accepts it. If signing in cannot show it (the server's access rules refuse the attempt, or accept any password) it **stops too**; `Database:AcceptUncheckedRolePasswords=true` lets an operator who has checked go on, with a warning, and never covers a role seen to accept `change-me`.
- **Decided 2026-12-01 (owner), what the hosts' database login can do** (gap G-39, `docs/requirements/proposal-database-login-limits.md`): remove the unused delete permissions and record platform administrator changes (FR-FND-009); make point-in-time recovery to storage the hosts cannot write or delete, with a recorded restore drill, a condition for production. **Accepted risk for R1:** this one login can still read and overwrite every organization's data, and ADR-002 is not changed. To be reopened before hosting organizations that do not trust the operator's hosts.
- Otherwise none open. In-memory signing keys remain possible in Development only, behind `Keys:AllowInMemorySigningKeys` *(architect decision, 2026-11-25, delegated by the owner)*.

## 10. BRS coverage
| FR | BRS reference |
|---|---|
| FR-FND-001 | §7.1, 7.3, 6.5 |
| FR-FND-002 | §6.3 |
| FR-FND-003 | §5.20 |
| FR-FND-004 | §5.20, 5.17 |
| FR-FND-005 | §6.5, 5.14 |
| FR-FND-006 | §7.2 |
| FR-FND-007 | §6.5, 13.1; SEC-010 |
| FR-FND-008 | §7.4 |
| FR-FND-009 | SEC-011 |
