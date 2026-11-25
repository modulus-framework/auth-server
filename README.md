# Synvro Identity

Open-source, self-hosted, multi-organization Identity and Access Management platform built on ASP.NET Core and OpenIddict.

**Current phase:** specification pack (spec-driven development). No code yet.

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
scripts/           pack checks (PowerShell 7)
```

## Verify the pack
```
pwsh scripts/check-all.ps1
```

## Releases
R1 = P0 requirements + TOTP, OIDC federation, basic ABAC, key lifecycle, sessions, audit. R1.1 = remaining P1 items. R2 = passkeys, SCIM, advanced ABAC and monitoring. R3 = SAML, advanced federation, risk-based authentication. See the roadmap.

## Status of this pack
Drafts for owner review. Values marked *(proposed)* are the author's recommended defaults. Licences in the dependency inventory are **unverified** until checked at version lock (M0).
