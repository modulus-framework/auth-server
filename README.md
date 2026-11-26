# Synvro Identity

Open-source, self-hosted, multi-organization Identity and Access Management platform built on ASP.NET Core and OpenIddict.

**Current phase:** implementation of release R1, spec-driven. The backend and a first Identity Console are partly built and **not production-ready**. How to run it, what works, what is missing and where to continue ("Start here"): [`docs/requirements/implementation-status.md`](docs/requirements/implementation-status.md) and the [security and integration gaps](docs/requirements/security-integration-gaps.md).

## Build and run
Needs the .NET SDK pinned in `global.json`; the integration tests and the Compose stack need a container engine; the web apps need Node (`cd web && npm ci`).
```
dotnet build Synvro.slnx        # warnings are errors
dotnet test Synvro.slnx
scripts/compose-smoke.sh        # development stack; COMPOSE="podman compose" for Podman
```
The development stack and the other end-to-end checks are described in [`deploy/compose/README.md`](deploy/compose/README.md). It is for development only.

## Start here
1. [`docs/requirements/BRS-review.md`](docs/requirements/BRS-review.md): what was wrong or missing in the BRS, and how it was resolved.
2. [`docs/requirements/open-questions.md`](docs/requirements/open-questions.md): decisions only the owner can make (product licence, NFR targets, R1 scope).
3. [`.specify/memory/constitution.md`](.specify/memory/constitution.md): the engineering rules.
4. [`docs/requirements/release-roadmap.md`](docs/requirements/release-roadmap.md): milestones M0–M9.
5. [`specs/`](specs/): one folder per module (`spec`, `plan`, `data-model`, `contracts`, `quickstart`, `tasks`).

## Layout
```
.specify/          constitution and templates
docs/requirements/ BRS baseline + amendments, SRS, NFRs, roadmap, traceability, glossary
docs/architecture/ overview, tenancy, state machines, data model, security, threat model, ADRs, spikes
docs/quality/      test strategy, security test plan, definition of done, spec conventions
docs/operations/   deployment, backup/DR, observability, runbooks
docs/compliance/   licence policy and dependency inventory
specs/             R1 module specs (000-021) and R2/R3 outlines (100-202)
src/  tests/       .NET solution: building blocks, modules, hosts and their tests
tools/             merge gates (licences, OpenAPI breaking changes)
deploy/            Dockerfile and the development Compose stack
web/               Identity Console and Account Portal (see web/README.md)
scripts/           spec checks (PowerShell 7) and Compose end-to-end checks
```

## Verify the specs
```
pwsh scripts/check-all.ps1
```

## Releases
R1 = P0 requirements + TOTP, OIDC federation, basic ABAC, key lifecycle, sessions, audit. R1.1 = remaining P1 items. R2 = passkeys, SCIM, advanced ABAC and monitoring. R3 = SAML, advanced federation, risk-based authentication. See the roadmap.

## Status of the specifications
Values marked *(proposed)* are recommended defaults not yet confirmed. Each entry of the dependency inventory states how far its licence has been checked. Accepted contract changes are recorded in [`docs/architecture/api/contract-changes.md`](docs/architecture/api/contract-changes.md).
