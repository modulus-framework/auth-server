# CLAUDE.md — Synvro Identity

Self-hosted, multi-organization IAM platform (.NET 10 / ASP.NET Core, OpenIddict, PostgreSQL, Valkey, OpenBao, React + TypeScript). **Spec-driven:** nothing is implemented without an accepted spec and plan.

## Status
Specification phase, **R1 spec pack implementation-ready** (see `docs/requirements/implementation-readiness.md`). **M0 has started:** the solution, building blocks, module-boundary rules, problem details and correlation ids exist (module 000 tasks T001–T022 done; module 001 (organization-tenancy) code-complete except the quickstart checkpoint; module 002 (platform-bootstrap) started: setup, platform administrators; module 013 (authorization) started: catalogue, role rules, RBAC authorizer, authz schema, role and assignment commands; module 004 (users-credentials) started: users schema, password hasher, platform identity port; module 007 (protocol) started on OpenIddict: per-organization issuer, discovery, JWKS, client credentials, authorization code with PKCE; module 009 (authentication flows): login page and logout; module 008 (applications) started: OAuth clients, hashed secrets, rotation, redirect URI rules; module 011 (sessions) started: server-side SSO sessions; password login with lockout in module 004; see each `tasks.md`). The spec pack is in `docs/` and `specs/`. First implementation milestone is **M0** (spikes S1–S4 + foundation) in `docs/requirements/release-roadmap.md`; ADR-002, ADR-003, ADR-006 and ADR-007 are Accepted (spikes S1–S4 done; M0 spikes complete). Terminology: the tenant is an **Organization** and its sub-boundary a **Unit** (ADR-021; formerly realm and organization).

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
| Per-module spec, plan, tasks | `specs/NNN-slug/` |
| Other coding agents, split of work | `AGENTS.md`; web agent brief in `web/README.md` |
| Traceability | `docs/requirements/traceability.csv` |
| What is built, test counts, open decisions, next steps | `docs/requirements/implementation-status.md` (update every session) |

## Workflow (Spec Kit style)
1. **Specify** → `specs/NNN-slug/spec.md` (behaviour only). 2. **Clarify** → resolve every `[NEEDS CLARIFICATION]`. 3. **Plan** → `plan.md`, `data-model.md`, `contracts/`, `research.md` (spikes). 4. **Tasks** → `tasks.md`. 5. **Implement** → tests first, one task at a time, build green after each.
Use `.specify/templates/` for new documents. Update `traceability.csv` when requirements change.

## Keeping the record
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
Code-level commands (build, test, migrations, compose) will be added here when module 000 lands.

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
scripts/compose-smoke.sh               # dev stack end to end (docker compose; COMPOSE="podman compose" for Podman), see deploy/compose/README.md
```
SDK pinned in `global.json` (10.0.403). Package versions are central in `Directory.Packages.props`; add a package only after its inventory entry and licence check.
