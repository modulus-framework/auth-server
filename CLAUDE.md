# CLAUDE.md — Synvro Identity

Self-hosted, multi-organization IAM platform (.NET 10 / ASP.NET Core, OpenIddict, PostgreSQL, Valkey, OpenBao, React + TypeScript). **Spec-driven:** nothing is implemented without an accepted spec and plan.

## Status
Implementation of R1 is under way (M0 complete; ADR-002, ADR-003, ADR-006 and ADR-007 Accepted, spikes S1–S4 done) and **not production-ready**. What is built, test counts, open decisions and the next step are in `docs/requirements/implementation-status.md`; open security and integration gaps in `docs/requirements/security-integration-gaps.md`. **Owner rule (2026-11-25):** no new major feature starts before those gaps are documented and prioritized. The spec pack is in `docs/` and `specs/`. Terminology: the tenant is an **Organization** and its sub-boundary a **Unit** (ADR-021; formerly realm and organization).

## Where things are
| Need | Read |
|---|---|
| Non-negotiable rules | `.specify/memory/constitution.md` |
| What the business asked for | `docs/requirements/BRS-v1.0-original.md` (frozen) + `BRS-v1.1.md` (amendments) |
| System-level requirements, roles | `docs/requirements/SRS.md` |
| Measurable NFRs | `docs/requirements/nfr-catalogue.md` |
| Release scope and milestones | `docs/requirements/release-roadmap.md` |
| Open questions / owner decisions | `docs/requirements/open-questions.md` |
| Architecture, tenancy, state machines, data model | `docs/architecture/` (ADRs in `adr/`, spikes in `spikes/`) |
| Consolidated system design + what to build in what order | `docs/architecture/system-design.md` |
| What is ready to implement, what is conditional | `docs/requirements/implementation-readiness.md` |
| HTTP contracts (OpenAPI 3.1) and permission catalogue | `specs/NNN-slug/contracts/openapi.yaml`, `docs/architecture/api/openapi-common.yaml`, `specs/013-authorization/contracts/permission-catalogue.md` |
| Threats and abuse cases (AB-nn) | `docs/architecture/threat-model.md` |
| What an integrating application or API must know | `docs/architecture/integrator-notes.md`, `src/ResourceServer/README.md` |
| Per-module spec, plan, tasks | `specs/NNN-slug/` |
| Other coding agents, split of work | `AGENTS.md`; web brief and commands in `web/README.md` |
| Traceability | `docs/requirements/traceability.csv` |
| What is built, test counts, open decisions, next steps | `docs/requirements/implementation-status.md` (update every session) |
| Open security and integration gaps, prioritized | `docs/requirements/security-integration-gaps.md` |
| Built but not yet verified: check first, tick when run | `docs/requirements/verification-backlog.md` |
| Accepted OpenAPI contract changes | `docs/architecture/api/contract-changes.md` |
| Description of the admin and account APIs as the code has it, and how they are deprecated | `docs/architecture/api/generated/openapi.yaml` (generated, do not edit), `docs/architecture/api/deprecation-policy.md` |

## Workflow (Spec Kit style)
1. **Specify** → `specs/NNN-slug/spec.md` (behaviour only). 2. **Clarify** → resolve every `[NEEDS CLARIFICATION]`. 3. **Plan** → `plan.md`, `data-model.md`, `contracts/`, `research.md` (spikes). 4. **Tasks** → `tasks.md`. 5. **Implement** → tests first, one task at a time, build green after each.
Use `.specify/templates/` for new documents. Update `traceability.csv` when requirements change.

## Keeping the record
The project is under Git: commit finished work in focused commits, contract changes separately; push only when asked. Never suppress the OpenAPI breaking-change gate.
At the end of a working session update `docs/requirements/implementation-status.md` (module table, test counts, decisions awaiting the owner) and the `tasks.md` of every module touched (`[x]` done, `[~]` partial plus a slice paragraph).

## Rules agents must follow
- Never take `organization_id` from a request body; use `IOrganizationContext`. Organization isolation fails closed (Constitution I).
- Deny by default. No wildcards in redirect URIs, CORS or scopes.
- OpenIddict packages only in the Protocol module's Infrastructure project. Modules reference each other's `Contracts` only.
- Never log, return or audit secrets, tokens, recovery codes or key material.
- Every privileged command writes its audit event in the same transaction.
- Test before implementation; tag tests with `FR` and `AS` ids.
- Add a dependency only after an entry exists in `docs/compliance/dependency-inventory.md` and its licence is on the allow-list.
- Use the state names in `docs/architecture/state-machines.md` verbatim.
- Do not invent requirements; if the spec is silent, add a `[NEEDS CLARIFICATION]` and ask.

## Checks (pack-level)
```
pwsh scripts/check-all.ps1                 # spec completeness + traceability
pwsh scripts/check-spec-completeness.ps1 -Strict   # also fails on open clarifications (use before accepting plans)
```

## Conventions
- IDs: `FR-<MOD>-NNN`, `AS-<MOD>-NN`, `AB-NN`, `NFR-<AREA>-NNN`, `ADR-NNN`, `T###`.
- Dates ISO-8601, timestamps UTC. UUIDv7 identifiers. snake_case in the database.
- Errors: RFC 9457 problem details with stable `code`.

## Code-level commands
```
dotnet build Synvro.slnx            # build everything (warnings are errors)
dotnet test Synvro.slnx             # all tests
dotnet test tests/Architecture.Tests   # module boundary rules (FR-FND-001)
dotnet test --filter "FR=FR-FND-003"   # tests of one requirement (tests carry FR and AS traits)
SYNVRO_UPDATE_API_DOCUMENT=1 dotnet test tests/Isolation.Tests --filter "FullyQualifiedName~committed_api_description"   # after changing an admin or account route: rewrites docs/architecture/api/generated/openapi.yaml
scripts/compose-smoke.sh               # dev stack end to end (docker compose; COMPOSE="podman compose" for Podman), see deploy/compose/README.md
scripts/compose-tenant-check.sh        # also compose-mail-check.sh, compose-invitation-check.sh, compose-mfa-check.py, compose-registration-check.py and compose-console-check.py (--browser): real workflows through the stack
python3 scripts/compose-owner-recovery-check.py # platform admins activate by mail; an owner recovery end to end (the 72 h wait is skipped with SQL); legal hold
python3 scripts/compose-device-reset-check.py # an organization that locked everyone out is returned to monitor by a request and two platform approvals (same needs; enforcing is done with SQL)
python3 scripts/compose-platform-key-check.py # a Platform Organization key revoked by two platform owners (request, refused self-approval, approval, lapsed request, cancel, the tenant key list and its refusal record)
python3 scripts/compose-introspection-check.py # introspection after a key revocation and during a suspension; resource audiences and Synvro.ResourceServer on the stack (needs the .NET SDK; on Windows run the checks with `py`)
python3 scripts/compose-erasure-check.py # a deleted organization erased end to end, one under legal hold untouched (the 30 day grace period is skipped with SQL)
python3 scripts/compose-rotation-check.py # Console and Account Portal client secrets replaced; sign-in goes on or recovers
python3 scripts/compose-units-check.py # units, groups, and a role given to a group reaching a member at their next request and leaving with them
python3 scripts/compose-application-claims-check.py # what an application sees: login_hint, role/permission/group and scope-mapped claims, acr, and deleting an application
python3 scripts/compose-device-check.py # device lock in a real Chromium: register, approve, enforce, refuse (needs `npm ci` in web/ and Playwright's Chromium; `DEVICE_BROWSER=firefox` runs it in Firefox)
python3 scripts/compose-account-device-check.py # an approved browser approves a waiting one from the Account Portal, only under `existing-device` (same needs)
python3 scripts/compose-federation-check.py # sign-in with a real Keycloak over TLS, the outbound guard on (module 014; needs openssl)
python3 scripts/compose-restore-check.py # backup, destroy, point-in-time restore of PostgreSQL and OpenBao (removes the stack's volumes)
python3 scripts/compose-proxy-check.py haproxy # also nginx; PROXY=haproxy|nginx runs compose-console-check.py through it
python3 scripts/compose-proxy-failover-check.py haproxy # also nginx: a gone or silent web instance costs a request 3 s, not an error (two containers, no stack)
python3 scripts/compose-logout-check.py # a platform sign-out of a tenant reaches a relying party over TLS: ES256 and RS256 logout tokens verified, refresh refused
python3 scripts/compose-jwks-check.py # a client authenticates with the keys it publishes, read over TLS with the outbound guard on (needs openssl)
python3 scripts/compose-webhook-check.py # webhooks delivered to a receiver over TLS with the outbound guard on: signature (also after rotation), private destinations refused (needs openssl)
python3 scripts/compose-production-check.py # installs deploy/production with production settings (own Compose project; needs openssl)
python3 scripts/compose-multi-instance-check.py # three web instances behind HAProxy: sign-in, key revocation and rotation, suspension; SCALE=3 PROXY=haproxy runs compose-console-check.py on them
python3 scripts/compose-runbook-check.py # performs the runbooks' steps with each fault made for real (removes the stack's volumes)
python3 scripts/compose-rollback-rehearsal.py # dry run of the plan's scenario A: the previous release (PREVIOUS=<commit>) upgraded to this tree, then its images started again over the migrated database; own Compose project, refuses to run next to the others (docs/operations/rehearsals/)
python3 scripts/compose-failover-rehearsal.py # scenario B: a streaming standby promoted after the primary is killed (SYNC=1 for remote_apply; PARTITION=1 cuts its network instead, B8); own Compose project; the rollback script also runs A4 (INCOMPATIBLE=1) and A5 (RESTORE=1)
NARROW=1 python3 scripts/compose-rollback-rehearsal.py # A4b: a migration that narrows a role grant the previous release uses (old images ready, old sessions fail with 500)
python3 scripts/compose-rolling-rehearsal.py # scenario A7: three web instances behind HAProxy replaced one at a time by the current tree, then back; tokens cross releases, traffic counted; own Compose project
python3 scripts/compose-quota-load-check.py # the admin API's per-organization quota under load: nothing refused under it, 429 over it, counted as admin_organization; own Compose project
python3 scripts/compose-alert-check.py # real Prometheus and Alertmanager deliver six alerts (removes the stack's volumes, like the others)
(cd web && npm run test -w console)    # web tests; also -w shared and -w account, and `npm run typecheck`
dotnet run --project tools/Synvro.Gates -- license    # licence gate
```
SDK pinned in `global.json` (10.0.403). Package versions are central in `Directory.Packages.props`; add a package only after its inventory entry and licence check.
