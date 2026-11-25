<!-- Provenance: the approved plan that produced this spec pack (2026-11-19). Parts F-K are the seed text from which docs/architecture/*, docs/requirements/* and specs/*/spec.md were derived. After generation, the files under docs/ and specs/ are the source of truth; this file is kept for provenance and is not updated. -->

# Synvro Identity: Production-Ready, Spec-Driven Development Pack

## Context

The BRS v1.0 (19 Nov 2026) describes a self-hosted, multi-organization IAM platform (ASP.NET Core / .NET 10, OpenIddict, PostgreSQL, Valkey, OpenBao, React+TS). It is a good *what* document, but it can't be built from yet:

- It has internal contradictions (see Part A).
- It leaves out the NFR numbers, operational targets and decisions an implementer needs.
- It has no testable requirement format, no traceability and no per-module design.

`E:\azim_synvro.identity` is empty (greenfield, not a git repo). The goal is to turn the BRS into a **Spec Kit-compatible spec pack** that a solo developer driving Claude Code can implement slice by slice. Decisions already made with the user:

- **Layout:** GitHub Spec Kit (`.specify/memory/constitution.md`, `specs/NNN-feature/{spec,plan,research,data-model,quickstart,tasks}.md` + `contracts/`).
- **Scope of this run:** full Release 1 spec pack. R2 and R3 modules get shorter outlines. No code scaffold yet.
- **Delivery:** solo developer + AI agents. Tasks are small vertical slices, each independently verifiable.

---

## Part A. BRS review: findings to resolve in BRS v1.1

The original v1.0 is kept verbatim as `docs/requirements/BRS-v1.0-original.md`. Findings go into `docs/requirements/BRS-review.md`, each with an ID, severity, resolution and owner. The resolutions below are my recommended defaults, and I'll mark them "proposed" until you confirm.

### A1. Contradictions and ambiguities

| # | Finding | Proposed resolution |
|---|---|---|
| F-01 | **Priorities and release table disagree.** Passkeys are P1 but sit in Release 2. External OIDC login is P1 but sits in Release 1. SCIM and SAML are P1/P2 but R2/R3. | Define the mapping explicitly: **R1 = all P0 + {TOTP, OIDC federation, basic ABAC, key lifecycle, sessions/audit}**. Other P1 items go to a scheduled **R1.1 backlog**, not left floating. |
| F-02 | **BR-007 vs §4.4.** Client IDs are "unique within the installation", but applications are organization-isolated. | `client_id` unique **per organization** (composite key), generated with an organization-agnostic random value. A `(organization_id, client_id)` unique index also protects against enumeration. |
| F-03 | **§5.14: "private keys never returned by APIs"** vs "key backup and recovery". | Recovery uses OpenBao snapshot and unseal procedures, or an **envelope-wrapped export** that needs a separate recovery-key ceremony. Never an API that returns key material. |
| F-04 | **Who authenticates the Identity Console admins?** The BRS mentions a Platform Organization but not bootstrap or dogfooding. | Platform Organization is a real organization. The Console is an OIDC client of it (BFF pattern). First-run bootstrap uses a one-time setup token, and bootstrap is audited. |
| F-05 | **"Delete organization" with archive/suspend** has no state machine. | Specify the organization lifecycle: `Provisioning → Active ⇄ Suspended → Archived → PendingDeletion (grace, slug reserved) → Deleted`. Every transition names who may trigger it and what it does to sessions, tokens and keys. |
| F-06 | **ABAC example includes `user.organization_id == resource.organization_id`.** An organization check inside a policy can be misconfigured. | Organization isolation is **enforced by the platform before policy evaluation**. Policies can never widen it. |
| F-07 | **BR-017 (token ≠ session) vs SEC-015 and AC-019 (revocation) vs "validate locally in <50 ms".** | ADR-005: short-lived JWT access tokens (5–10 min) for normal APIs. Reference tokens (introspection) for sensitive resources. Revocation propagates through refresh-token and session invalidation and a Valkey deny-list. |
| F-08 | **Priority P0 vs Mutual TLS, PAR and Token Exchange.** These depend on what OpenIddict actually supports. | Verify against OpenIddict's current feature list in spike S1. Anything unsupported is a custom extension or dropped. |
| F-09 | **Admin roles vs organization isolation.** Is "Organization Owner" (BRS §3) a platform-granted or organization-local role? Can a Platform Admin read organization user data? | Platform admins manage organization *lifecycle and config* but **not** organization end-user data by default. Access to user data needs an audited "break-glass" grant. |
| F-10 | **User-visible "Deleted" status vs audit retention vs privacy erasure.** | ADR-018: anonymize PII on deletion, keep a pseudonymous tombstone and audit rows. Retention-vs-erasure precedence is documented per data class. |

### A2. Missing requirements to add

- **Measurable NFRs.** Proposed baselines (all flagged "to confirm"):
  - Auth-path availability 99.9%.
  - RPO ≤ 5 min (WAL archiving), RTO ≤ 1 h.
  - Reference load: 100 organizations, 1 M users total, 200 auth req/s sustained, 1 000 req/s token validation.
  - Rate-limit defaults per endpoint.
  - Log and audit retention defaults.
- **Security baseline.**
  - OWASP ASVS L2 (L3 for the key and token modules).
  - NIST SP 800-63B password policy defaults.
  - Argon2id parameters, plus a breached-password check that works offline.
  - Algorithm allow-list (ES256/RS256/EdDSA, no `none`, no HS* for public clients).
  - Cookie and CSP policy.
  - Admin step-up and break-glass.
  - Audit-log tamper evidence (hash chain).
- **Privacy and compliance.** GDPR data-subject export and erasure, consent records, data-residency statement, DPA-friendly audit design.
- **Operational.**
  - Upgrade and migration policy (expand/contract migrations, rollback).
  - Backup frequency and restore drills.
  - Config-as-code export/import schema versioning.
  - Support matrix (browsers, PostgreSQL, Valkey and OpenBao versions).
  - Time-sync dependency.
  - Email-deliverability guidance (SPF/DKIM/DMARC).
- **Quality.**
  - Accessibility (WCAG 2.2 AA) for the Auth and Account portals.
  - i18n/RTL.
  - Supply chain: SBOM (CycloneDX), signed container images, pinned dependencies.
- **Product's own license.** BRS says "100% open-source" but never says which license *Synvro* ships under. This is an open decision (ADR-015). It affects Grafana (AGPL) and any copyleft dependency.

### A3. Licensing and dependency risks to gate (ADR-014, license allow-list in CI)

- **Grafana OSS (AGPL-3.0):** run it as a separate, unmodified service and never link it. Treat it as optional in the Compose file.
- **Valkey vs Redis:** use Valkey only (BSD-3). Pin the client library, which must be license-clean (StackExchange.Redis is MIT).
- **SAML library (R3):** **unverified.** Several .NET SAML libraries are SP-only in their open edition or dual-licensed. Shortlist (ITfoxtec.Identity.Saml2, Sustainsys.Saml2, others) and decide in a dedicated spike before R3. Don't assume.
- **Job scheduling and others:** prefer MIT/Apache-2.0 (Quartz.NET). Avoid anything with an LGPL-only core or a paid tier.
- **Radix, Tailwind, Dapper, Serilog, OpenTelemetry, Otp.NET, fido2-net-lib:** acceptable on paper. Re-verify the exact version's license at lock time.

### A4. Architectural risks to spike before locking designs

| Spike | Question | Blocks |
|---|---|---|
| **S1 OpenIddict multi-organization** | Can one OpenIddict server serve many issuers, per-organization signing and encryption keys, and per-organization client and scope stores? Options: (a) custom event handlers plus an organization-scoped store with `OrganizationId` on custom EF entities; (b) per-organization service container (Orchard Core style); (c) a thin protocol layer of your own. Also check PAR, token exchange and mTLS support. | 001, 007, 008, 011 |
| **S2 OpenBao key lifecycle** | Transit (non-exportable keys, sign via OpenBao) vs KV (key material in app memory). Latency on the token-signing hot path, and overlap and rotation. | 011 |
| **S3 RLS + EF Core** | `SET LOCAL app.organization_id` per transaction with PgBouncer/Npgsql pooling, EF global query filters and Dapper reads. Failure mode when the context is missing (must fail closed). | 001, all data modules |
| **S4 Auth portal topology** | Server-rendered Razor/minimal pages vs React SPA for login/consent pages (CSP, XSS surface, accessibility, theming without tenant JS). **Recommendation:** server-rendered login/consent, and React only for Console and Account portal. | 005, 016 |

---

## Part B. Target repository layout

```
E:\azim_synvro.identity\
├── CLAUDE.md                          # how agents work in this repo (commands, rules, spec workflow)
├── README.md
├── .specify/
│   ├── memory/constitution.md         # non-negotiable engineering principles
│   └── templates/                     # spec / plan / tasks / checklist templates
├── docs/
│   ├── requirements/
│   │   ├── BRS-v1.0-original.md
│   │   ├── BRS-review.md              # Part A findings, with status
│   │   ├── BRS-v1.1.md                # corrected baseline
│   │   ├── SRS.md                     # system-level: actors, scope, constraints, interfaces
│   │   ├── nfr-catalogue.md           # measurable NFRs with IDs and test methods
│   │   ├── glossary.md
│   │   ├── traceability.csv           # BRS-ID → spec FR-ID → test-ID → release
│   │   └── release-roadmap.md         # R1 / R1.1 / R2 / R3, entry and exit criteria
│   ├── architecture/
│   │   ├── overview.md                # C4 context/container/component (Mermaid)
│   │   ├── modules-and-boundaries.md  # module map, allowed dependencies, public contracts
│   │   ├── tenancy.md                 # organization resolution, isolation layers, context flow
│   │   ├── data-architecture.md       # schema conventions, migrations, partitioning
│   │   ├── threat-model.md            # STRIDE per trust boundary, abuse cases
│   │   ├── security-baseline.md       # ASVS mapping, crypto, cookies, CSP
│   │   └── adr/                       # ADR-001 … ADR-018
│   ├── quality/
│   │   ├── test-strategy.md           # pyramid, tooling, conformance suites
│   │   ├── definition-of-done.md
│   │   └── security-test-plan.md
│   ├── operations/
│   │   ├── deployment.md              # Compose / Dokploy topology
│   │   ├── backup-recovery-dr.md
│   │   ├── observability.md           # logs, metrics, traces, alerts, SLOs
│   │   └── runbooks/                  # key compromise, organization restore, Valkey/OpenBao outage
│   └── compliance/
│       ├── license-policy.md          # allow-list, review process
│       └── dependency-inventory.md    # filled per dependency with exact version and license
└── specs/
    ├── 000-platform-foundation/
    ├── 001-organization-tenancy/
    │   ├── spec.md  plan.md  research.md  data-model.md  quickstart.md  tasks.md
    │   └── contracts/                 # openapi.yaml, events.md, error-catalogue
    └── … (module list in Part D)
```

---

## Part C. Cross-cutting artifacts

### C1. Constitution (`.specify/memory/constitution.md`)

Short, enforceable, with a "how it's checked" line per principle:

1. **Organization isolation is enforced below the business logic.** DB RLS plus EF query filters plus an `IOrganizationContext` that fails closed. No handler takes `organizationId` from a request body.
2. **Deny by default** for authorization, redirect URIs, CORS, scopes and grants.
3. **Protocol code is OpenIddict's, domain code is ours.** Boundary 1 and 2 of the BRS are enforced by architecture tests.
4. **No secret ever leaves its vault in cleartext** (keys, client secrets, recovery codes, tokens). Logs and audit are scrubbed by a typed redaction layer.
5. **Every privileged action is audited**, and audit is written in the same transaction (outbox).
6. **Test-first with the spec.** Each acceptance scenario in `spec.md` becomes an automated test before implementation.
7. **Contract-first APIs** (OpenAPI in `contracts/`, with CI contract tests).
8. **Modular monolith boundaries** are verified (ArchUnitNET/NetArchTest). Modules talk through public contracts and domain events only.
9. **License gate**: no dependency without an approved license entry. CI fails otherwise.
10. **Simplicity**: no abstraction, option or setting without a requirement ID that needs it.

### C2. Requirement format

- Functional requirements are written in **EARS** form ("When …, the system shall …"), IDs `FR-<MODULE>-NNN`, each mapped to the BRS ID(s) it satisfies.
- User stories have priority, an independent test, and **Given/When/Then** acceptance scenarios.
- NFRs are `NFR-<AREA>-NNN` with a metric, target, measuring method and environment.
- Each module's `spec.md` ends with: edge cases, abuse cases (from the threat model), out-of-scope, open questions (`[NEEDS CLARIFICATION]` markers, which must reach zero before `plan.md` is accepted).

### C3. Per-module `plan.md` template

Technical context, constitution check, module boundary (public API, events published or consumed), data model and migrations, key algorithms, security considerations, observability (metrics, log events, audit events), failure modes, rollout and rollback, and a test strategy mapped to spec scenarios.

### C4. `tasks.md` conventions (solo + AI agents)

- IDs `T001…`, grouped by user story, with `[P]` for safe parallelism.
- Each task: ≤ ~half a day, touches a named file set, cites FR IDs, **test task before implementation task**, and has a done-check (command to run).
- Order keeps the solution green after every task (compiles, tests pass, migrations apply).
- Every module ends with a **vertical-slice demo task** (curl or Playwright script in `quickstart.md`).

### C5. Initial ADR set (each with context, options, decision, consequences, status)

| ADR | Topic | Notes |
|---|---|---|
| 001 | Modular monolith + enforced boundaries | Solution layout, module template, ArchUnit rules |
| 002 | Multi-organization tenancy model | Shared DB + `organization_id` + RLS + query filters; hostname→organization resolution; caching |
| 003 | OpenIddict multi-organization integration | Outcome of spike S1 |
| 004 | User store | Custom domain model, **not ASP.NET Core Identity's stores**; Argon2id behind `IPasswordHasher` |
| 005 | Token strategy and revocation | JWT vs reference, lifetimes, deny-list, introspection |
| 006 | Key management on OpenBao | Outcome of spike S2; lifecycle state machine; overlap; emergency revocation |
| 007 | Frontend topology | Console as BFF (no tokens in browser); portals; outcome of S4 |
| 008 | Authorization engine | RBAC model, ABAC condition language (typed JSON conditions, versioned), decision logging, OPA seam |
| 009 | Cache and rate limiting on Valkey | Failure mode: fail-closed for security counters, fail-open for read caches |
| 010 | Audit integrity | Append-only, hash chain, partitioning, export |
| 011 | Eventing and jobs | Transactional outbox, in-process bus, Quartz.NET, organization context propagation |
| 012 | API conventions | RFC 9457 problem details, cursor pagination, `Idempotency-Key`, versioning, correlation IDs |
| 013 | Observability | Serilog + OpenTelemetry + Prometheus; PII redaction; SLOs |
| 014 | License policy and dependency gate | Allow-list, CI check, SBOM |
| 015 | Synvro's own license | **Open decision for the user** |
| 016 | Bootstrap and configuration | First-run, secrets, config-as-code export/import |
| 017 | SAML library selection | Deferred to R3 spike |
| 018 | Privacy, retention and erasure | Data classes, anonymization, legal-hold precedence |

### C6. Threat model

STRIDE per trust boundary (browser↔Auth host, Console↔API, API↔Postgres, API↔OpenBao, federation callbacks, SCIM). It gives each abuse case an ID that module specs must cite. Minimum abuse cases: cross-organization token replay, `Host` header spoofing, open redirect, redirect-URI confusion, refresh-token theft/reuse, mix-up attacks on federation, account-linking takeover, tenant-supplied HTML/template injection, key-compromise response, audit tampering, admin privilege escalation.

---

## Part D. Module specs (`specs/NNN-*`)

Dependency order. R1 modules get the complete spec/plan/data-model/contracts/tasks set. R2 and R3 get a `spec.md` outline (stories, FR list, open questions, dependencies) only.

| # | Module | BRS sources | Release |
|---|---|---|---|
| 000 | Platform foundation: solution layout, module template, CI, Compose, config, observability baseline, error model, API conventions | §6.5, §7, §16 | R1 |
| 001 | Organization and tenancy: hostname resolution, lifecycle state machine, isolation, slug rules, RLS | §4, 5.2, BR-001–006, 020–021 | R1 |
| 002 | Platform bootstrap and administrators | 5.1, F-04 | R1 |
| 003 | Notifications (SMTP, templates, outbox delivery, retry) | 5.18 | R1 (email only) |
| 004 | Users and credentials: lifecycle, statuses, password policy, lockout, recovery, verification, self-registration, import/export | 5.3 | R1 |
| 005 | Units and groups | 5.4 | R1 |
| 006 | Key lifecycle: signing/encryption keys per organization, rotation, emergency revocation, JWKS | 5.14, 10.5 | R1 |
| 007 | OIDC/OAuth protocol layer on OpenIddict | 5.7 | R1 (code+PKCE, client credentials, refresh; device flow R1.1) |
| 008 | Applications and scopes/resources | 5.8, 5.9 | R1 |
| 009 | Authentication flows and Auth Portal: login, logout, SSO, MFA challenge, reauth, step-up | 5.5, 8.2 | R1 |
| 010 | MFA/TOTP and recovery codes | 5.6 (TOTP part) | R1 |
| 011 | Sessions and devices | 5.11 | R1 |
| 012 | Consent | 5.15 | R1 |
| 013 | Authorization: RBAC + basic ABAC policy engine (versioning, test, publish, rollback, decision log) | 5.10 | R1 |
| 014 | OIDC federation (Google, Entra ID, generic OIDC, another Synvro), account linking | 5.12 | R1 |
| 015 | Audit and security events: write path, search, export, retention, integrity | 5.17 | R1 |
| 016 | Management API surface and platform services: OpenAPI, rate limiting, idempotency, webhooks (outbound, signed) | 5.20 | R1 |
| 017 | Identity Console (React/TS): navigation, RBAC-filtered UI, BFF | 8.1 | R1 |
| 018 | Account Portal | 8.3 | R1 |
| 019 | Branding and templates (safe, no tenant JS, strict CSP) | 5.19 | R1.1 |
| 020 | Reporting and dashboards | 5.21, §12 | R1 (core counters) / R1.1 (PDF exports) |
| 021 | Operations: health/readiness, backup/restore, DR, upgrade, runbooks | 6.3, 6.4 | R1 |
| 100 | Passkeys and security keys (WebAuthn/FIDO2) | 5.5, 5.6 | R2 |
| 101 | SCIM 2.0 | 5.16 | R2 |
| 102 | Advanced ABAC (OPA seam) | 5.10 | R2 |
| 103 | Advanced security monitoring | 5.17 | R2 |
| 104 | Phone and SMS/voice OTP | 5.5 | R2 |
| 106 | Authentication policy and assurance levels | 5.5, 5.6 | R2 |
| 200 | SAML 2.0 IdP/SP (after license spike) | 5.13 | R3 |
| 201 | Advanced enterprise federation | 5.12 | R3 |
| 202 | Risk-based authentication | 5.5 | R3 |
| 105 | Mobile push authentication | A-16 | R3 |

Each R1 `spec.md` also has a **BRS coverage table** (BRS-ID → FR-ID), and `traceability.csv` aggregates them.

---

## Part E. Authoring order and execution plan (after approval)

1. **Skeleton.** Create the directory tree, the constitution, templates, `CLAUDE.md`, glossary and the verbatim BRS v1.0 original.
2. **BRS review and v1.1.** Write `BRS-review.md` (Part A), then the corrected `BRS-v1.1.md`. Re-confirm the open decisions with you (license, NFR numbers, R1 scope) before going further.
3. **SRS + NFR catalogue + roadmap + test strategy + DoD.**
4. **Architecture set.** Overview, tenancy, modules and boundaries, security baseline, threat model, then ADRs 001–018. Spikes S1–S4 are written up as `research.md` entries with explicit questions, success criteria and a time-box. Findings from a spike may be pending, and ADRs 003, 006 and 007 stay `Proposed` until the spike runs.
5. **Module specs 000 → 021 in dependency order.** Specs for independent modules can be drafted in parallel by agents, but `001`, `007`, `011` and `006` get written by me first because everything else cites them. A consistency pass follows.
6. **Traceability and quality gates.** Build `traceability.csv`, then run the verification checks below.
7. **R2/R3 outlines** and `release-roadmap.md` exit criteria.

Implementation (not part of this run) then proceeds spike-first (S1–S3), then 000 → 001 → 002 …, each as `specify → clarify → plan → tasks → implement`.

---

## Verification (how we know the pack is complete and consistent)

Run as small scripts in `scripts/` (PowerShell or Python), also wired into CI later:

1. **Coverage.** Every BRS requirement ID (PLT-, RLM-, USR-, BR-, SEC-, AC-, plus feature bullets) appears in `traceability.csv` with a release and an owning spec. Zero unmapped P0.
2. **Spec completeness.** Every FR has ≥ 1 Given/When/Then scenario. Every `[NEEDS CLARIFICATION]` is in the `BRS-review.md` or module open-question list, and none remain in R1 specs marked "plan accepted".
3. **Link and format check.** Markdown link check and Mermaid parse, with ADR numbering contiguous and all statuses valid.
4. **Consistency read-through.** Terms match the glossary, lifecycle states are identical across specs (organization, user, key, session), and every module's published events and dependencies are consistent with `modules-and-boundaries.md`.
5. **Threat-model linkage.** Every abuse case ID is cited by ≥ 1 spec and ≥ 1 test scenario.
6. **License sheet.** `dependency-inventory.md` lists every named dependency with license and "verified / to verify" status. Anything unverified (SAML library) is marked as such.
7. **Dry-run `tasks.md`.** Pick module 001 and walk its first five tasks to confirm they're unambiguous enough for an agent to execute without further questions.

## Open decisions to confirm with the user during execution

- Synvro's own license (ADR-015).
- NFR targets in A2 (availability, RPO/RTO, capacity).
- Confirm "R1 = P0 + {TOTP, OIDC federation, basic ABAC, key lifecycle, sessions, audit}" and R1.1 backlog (F-01).
- Admin access to organization user data via break-glass only (F-09).

---
---

# FULL SPECIFICATION CONTENT

Parts F–K below are the substantive content that the spec pack will contain. They are written at the level of detail the final `docs/` and `specs/` files will carry, and they are the seed text for them. Values marked **(proposed)** are defaults I recommend and need your confirmation.

---

## Part F. Architecture detail

### F1. Solution structure (.NET 10)

```
src/
├── Host/
│   ├── Synvro.Host.Web              # single deployable: Auth endpoints + Admin API + Account API + static SPAs
│   └── Synvro.Host.Worker           # background jobs (outbox dispatcher, key rotation, retention, notifications)
├── BuildingBlocks/
│   ├── Synvro.BuildingBlocks.Domain         # Entity, AggregateRoot, DomainEvent, Result<T>, StronglyTypedId
│   ├── Synvro.BuildingBlocks.Application    # ICommand/IQuery, pipeline behaviours (validation, authz, audit, tx)
│   ├── Synvro.BuildingBlocks.Infrastructure # EF base, RLS interceptor, outbox, clock, redaction
│   ├── Synvro.BuildingBlocks.Organizations         # IOrganizationContext, OrganizationId, resolution abstractions (shared kernel)
│   └── Synvro.BuildingBlocks.Observability
└── Modules/
    └── <Module>/                    # one set per module in Part D
        ├── Synvro.Modules.<M>.Contracts       # public: commands/queries DTOs, integration events, service interfaces
        ├── Synvro.Modules.<M>.Domain
        ├── Synvro.Modules.<M>.Application
        ├── Synvro.Modules.<M>.Infrastructure  # EF configs, repositories, Dapper queries, migrations (own schema)
        └── Synvro.Modules.<M>.Api             # minimal-API endpoint groups, OpenAPI metadata
tests/
├── Architecture.Tests            # boundary rules (ArchUnitNET/NetArchTest)
├── <Module>.UnitTests / <Module>.IntegrationTests   # Testcontainers: PostgreSQL, Valkey, OpenBao
├── Conformance.Tests             # OIDC conformance, SCIM (R2), SAML (R3) harnesses
├── Isolation.Tests               # cross-organization negative suite (runs against every endpoint)
└── Load.Tests                    # k6 or NBomber scripts
web/
├── console/        # React + TS + Vite + Radix + Tailwind (admin)
├── account/        # React + TS (end-user portal)
└── shared/         # design tokens, API client generated from OpenAPI
deploy/             # compose.yml, compose.prod.yml, haproxy/nginx, otel, prometheus, grafana (optional), openbao
```

**Boundary rules (enforced by `Architecture.Tests`):**
- A module may reference **only** another module's `.Contracts` assembly.
- `Domain` references nothing but BuildingBlocks.Domain. `Application` never references `Infrastructure`.
- Only `Modules.Protocol.Infrastructure` may reference OpenIddict packages (Boundary 1 vs 2).
- Each module owns its **PostgreSQL schema** (`organizations`, `platform`, `api`, `users`, `units`, `authn`, `mfa`, `authz`, `apps`, `protocol`, `keys`, `sessions`, `consent`, `federation`, `audit`, `notify`, `branding`, `reporting`). Cross-schema FKs are forbidden. Cross-module reads go through Contracts or an explicit read-model.
- Cross-module side effects use **integration events via the transactional outbox**, never direct calls inside a transaction.

### F2. Tenancy and organization resolution

**Resolution pipeline (first middleware, before auth, CORS and routing to organization endpoints):**
1. Take the `Host` from the request. Behind a trusted proxy use `X-Forwarded-Host` **only if** the peer IP is in `TrustedProxies`. Otherwise ignore.
2. Normalize (lowercase, strip port, IDNA/punycode, reject non-LDH).
3. Look up `organization_domains(hostname)` in an in-memory cache backed by Valkey and PostgreSQL. A negative result is cached briefly.
4. Unknown host: `421 Misdirected Request` (HTML or problem+json by `Accept`). **No fallback organization.**
5. Organization status not `Active` (Suspended/Archived/PendingDeletion): `403` organization-unavailable page. Authentication endpoints refuse.
6. Populate scoped `IOrganizationContext { OrganizationId, Slug, Issuer, Settings(version) }`.
7. The platform admin API is served on the platform-organization host. Organization-scoped admin routes are `/admin/v1/organizations/{organizationId}/…` and are authorized against `organizationId` in the path **and** the caller's grants, never against any body field.

**Isolation layers (defence in depth, all required):**
| Layer | Mechanism | Fails |
|---|---|---|
| L1 request | `IOrganizationContext` required by every organization-scoped handler (pipeline behaviour throws if absent) | closed |
| L2 EF | Global query filter `e => e.OrganizationId == ctx.OrganizationId` on every `IOrganizationOwned` entity. `IgnoreQueryFilters` forbidden outside an allow-listed `PlatformScope` (arch-test) | closed |
| L3 Dapper | All read queries go through `IOrganizationQuery` helper that injects `organization_id = @organizationId`. Raw SQL review rule + analyzer | closed |
| L4 PostgreSQL | RLS policy `USING (organization_id = current_setting('app.organization_id')::uuid)`. App role is not table owner. `SET LOCAL app.organization_id` is issued by a connection/transaction interceptor. A missing setting yields zero rows | closed |
| L5 cache/keys | Valkey keys prefixed `r:{organizationId}:`. OpenBao paths `organizations/{organizationId}/…` with per-organization policies | closed |
| L6 tests | `Isolation.Tests` replays every organization-scoped endpoint with organization B's token against organization A's resources, expects 404/403 | gate |

Background jobs carry `organization_id` in the job payload and establish `IOrganizationContext` explicitly. A job without it is rejected. Platform-wide jobs run in `PlatformScope` and iterate organizations.

### F3. State machines (authoritative; every spec must use these names)

**Organization:** `Provisioning → Active ⇄ Suspended → Archived → PendingDeletion → Deleted`
- `Provisioning→Active` requires: hostname validated and unique, issuer set, initial signing and encryption keys created, default policies written, default roles seeded. Failure leaves `Provisioning` and is retried or rolled back (saga with compensations).
- `Suspended`: all auth, token, introspection and userinfo requests refused. Existing sessions are not valid. Admin read access is retained. Reversible.
- `Archived`: read-only, no auth. Reversible by platform admin.
- `PendingDeletion`: grace period (default 30 days **(proposed)**), slug and hostnames reserved, restore possible. Then hard-delete job removes data (keys destroyed last) and writes a tombstone `{organization_id, slug, deleted_at}`. Slug stays reserved for `slug_reservation_days` (default 365 **(proposed)**).

**User:** `Pending → Active ⇄ Inactive`, `Active ⇄ Locked` (automatic, time-boxed), `Active ⇄ Suspended`, `* → Archived`, `* → Deleted` (anonymize PII). `Locked` expires automatically, `Suspended` and `Inactive` need an admin.
- Only `Active` may authenticate.

**Signing/encryption key:** `Generated → Active → Retiring → Retired → Destroyed`, with `Revoked` reachable from `Generated|Active|Retiring`.
- Exactly one `Active` key per `(organization, purpose, algorithm)`.
- `Retiring` keys stay in JWKS until `max(token lifetime) + clock skew`. `Retired` is removed from JWKS.
- `Revoked` is removed from JWKS **immediately**, and tokens signed by it are rejected (by `kid` deny-list in the validator, and the resource server must refresh JWKS, so an introspection fallback is documented).
- Rotation default: signing every 90 days, activation overlap 24 h, retention for validation = longest token lifetime + 1 h **(proposed)**.

**Session:** `Active → Idle-Expired | Expired | Revoked`. A revoked session never returns to Active (BR-013). A new login creates a new session.

**Refresh-token family:** `Active → Rotated(each use) → Revoked(family on reuse)`. Replay of a rotated token revokes the whole family and the linked session, emits a `security.refresh_reuse_detected` event.

**Application credential:** `Active → Expiring(grace) → Expired | Revoked`. At most two valid secrets during rotation (overlap window, default 24 h **(proposed)**).

**Policy version:** `Draft → Tested → Published → Superseded`. Rollback re-publishes an earlier version as a new version (history is immutable).

### F4. Logical data model (key tables; all organization-owned tables carry `organization_id uuid NOT NULL`, `created_at`, `updated_at`, `row_version`)

| Schema | Tables (key columns / constraints) |
|---|---|
| `organizations` | `organizations(id, slug UNIQUE, name, status, issuer UNIQUE, settings_jsonb, settings_version)`, `organization_domains(organization_id, hostname UNIQUE)`, `reserved_slugs(slug, reason, reserved_until)`, `organization_tombstones` |
| `platform` | `platform_settings`, `platform_admins(id, user_ref, roles)`, `feature_flags` (platform-scoped, **not** RLS) |
| `users` | `users(id, organization_id, username CI-unique per organization, status, locale, tz, attributes_jsonb, deleted_at)`, `user_emails(user_id, email_normalized, verified_at, is_primary)` UNIQUE `(organization_id, email_normalized)` where verified, `user_phones`, `user_profiles`, `password_credentials(user_id, hash, algo_params, changed_at, must_change)`, `password_history(user_id, hash)` |
| `units` | `units(id, organization_id, parent_id, name, status)`, `unit_members(unit_id, user_id, role)`, `groups(id, organization_id, unit_id NULL, parent_id NULL, name)`, `group_members` |
| `authn` | `authenticators(id, user_id, type[totp|passkey|email_otp], secret_ref/enc, confirmed_at, last_used_at)`, `recovery_codes(user_id, code_hash, used_at)`, `login_attempts(organization_id, subject_hash, ip, outcome, at)`, `login_challenges` |
| `authz` | `roles(id, organization_id, app_id NULL, unit_id NULL, name, parent_role_id)`, `permissions(id, organization_id, app_id NULL, key)`, `role_permissions`, `role_assignments(subject_type, subject_id, role_id, scope_type, scope_id)`, `policies(id, organization_id, key)`, `policy_versions(policy_id, version, state, definition_jsonb, hash, published_by)`, `decision_log(…)` partitioned |
| `apps` | `applications(id, organization_id, client_id, type, status, settings_jsonb)` UNIQUE `(organization_id, client_id)`, `application_credentials(app_id, kind, secret_hash/jwk, state, expires_at)`, `redirect_uris`, `post_logout_uris`, `allowed_origins`, `scopes(id, organization_id, name UNIQUE per organization, consent_required, claims)`, `resources(id, organization_id, audience UNIQUE per organization)`, `resource_scopes` |
| `protocol` | OpenIddict stores via **custom entity types carrying `organization_id`** (`OpenIddictApplication/Authorization/Scope/Token`), keyed and filtered by organization. Mapping rows `apps.applications ↔ protocol.applications` |
| `keys` | `key_versions(id, organization_id, purpose, algorithm, state, kid UNIQUE, public_jwk, vault_ref, activate_at, retire_at, revoked_at, revoked_reason)`, `key_events` |
| `sessions` | `sessions(id, organization_id, user_id, created_at, last_seen_at, idle_expires_at, abs_expires_at, status, auth_methods, acr, ip, ua_hash)`, `session_clients(session_id, app_id)`, `device_registrations(id, user_id, public_key, enrolled_at, revoked_at)` |
| `consent` | `user_consents(user_id, app_id, granted_scopes[], granted_at, expires_at, revoked_at)` |
| `federation` | `identity_providers(id, organization_id, alias, type, config_jsonb, secret_ref, enabled)`, `external_accounts(id, organization_id, user_id, idp_id, subject, linked_at)` UNIQUE `(idp_id, subject)`, `mappers` |
| `audit` | `audit_events(id, organization_id NULL for platform, occurred_at, actor_type/id, action, target_type/id, outcome, correlation_id, ip, data_jsonb(redacted), prev_hash, hash)` monthly partitions, `security_events` |
| `notify` | `templates`, `deliveries(id, organization_id, channel, status, attempts, next_attempt_at, error)`, `outbox_messages` (shared building block) |

**Conventions:** UUIDv7 ids, `timestamptz` UTC only, snake_case, optimistic concurrency via `row_version`, soft-delete only where specified (users), migrations are expand/contract and forward-only, each module owns its migration history table.

### F5. Authorization model

**RBAC:** `permission = "<resource>.<action>"` (e.g. `orders.read`). Roles hold permissions, can inherit (acyclic, max depth 5 **(proposed)**), and are scoped at `organization`, `unit` or `application`. Assignments go to users or groups (group assignment resolves through nested membership, bounded depth).

**Admin permissions (control plane)** are a fixed, code-defined catalogue (`organization.create`, `user.suspend`, `app.secret.rotate`, `key.revoke`, `audit.read`, …) mapped to built-in roles: `platform-owner`, `platform-admin`, `organization-owner`, `organization-admin`, `security-admin`, `app-admin`, `unit-admin`, `auditor`. Built-in roles are immutable. Custom roles can compose catalogue permissions.

**ABAC policy definition (versioned JSON, evaluated by a pure, side-effect-free engine):**
```json
{
  "schema": 1, "id": "orders-read-same-dept", "effect": "allow",
  "target": { "permissions": ["orders.read"], "resources": ["orders"] },
  "condition": {
    "all": [
      { "eq": [ { "attr": "subject.department_id" }, { "attr": "resource.department_id" } ] },
      { "gte": [ { "attr": "context.acr" }, "mfa" ] },
      { "within": [ { "attr": "context.time" }, "08:00", "18:00", "Asia/Dhaka" ] }
    ]
  }
}
```
- Operators (R1): `eq ne in contains gt gte lt lte within all any not exists`. No arbitrary code, loops or I/O. Max depth, max size and time budget are enforced.
- **Decision algorithm:** deny-by-default. Explicit `deny` wins over `allow`. Evaluation order is organization guard, RBAC permission check, then ABAC conditions. The organization guard is **outside** policy and non-overridable.
- `POST /authz/v1/decisions:evaluate` (for resource servers) takes `{subject, action, resource{type,id,attributes}, context}` and returns `{decision, reasons[], policyVersions[], decisionId}`. The decision is logged (sampled for allows, always for denies; configurable).
- Policy lifecycle: `draft → test (fixture cases must pass) → publish → rollback`. Publish is atomic and invalidates the cache by `policy_set_version`.
- A **simulation endpoint** evaluates a policy draft against supplied fixtures without persisting.

### F6. Protocol and token defaults (all per-organization configurable within platform ceilings)

| Item | Default **(proposed)** | Ceiling (platform policy) |
|---|---|---|
| Access token | JWT, 10 min, `ES256` | 60 min |
| ID token | 10 min | 60 min |
| Refresh token | 14 d sliding, 90 d absolute, rotation on, reuse detection on | 1 y absolute |
| Auth code | 60 s, single use, PKCE `S256` mandatory | 5 min |
| Device code | 10 min, polling interval 5 s | 15 min |
| Signing algs | ES256 (default), RS256 (compat), EdDSA (opt-in) | `none`/HS* never for asymmetric clients |
| Encryption | Optional JWE for ID/access tokens per app (`ECDH-ES`+`A256GCM`) | none |
| Grants | `authorization_code`, `client_credentials`, `refresh_token`, `device_code`(R1.1) | implicit and ROPC **blocked by policy and by code** |
| Redirect URI | Exact string match (loopback ports allowed for native per RFC 8252) | no wildcards |
| `iss` | `https://<organization-host>/` unique per organization; discovery at `<issuer>/.well-known/openid-configuration` | |
| Audience | One `aud` per resource via `resource` indicator (RFC 8707), validated in resource servers | |
| Sensitive resources | Reference tokens, introspected | |
| Consent | First-party apps can skip; third-party always prompt; remembered with expiry | |

Reuse/replay controls: `jti` tracked for refresh and code only. DPoP (RFC 9449) is listed as an R2 candidate and not committed.

### F7. Security baseline (concrete parameters **(proposed)**)

- **Password hashing:** Argon2id, parameters chosen by benchmark in M2 so one hash takes ≈100 ms on reference hardware, never below `m=19 MiB, t=2, p=1` (superseded wording; see security-baseline.md), per-hash random salt, optional server-side pepper from OpenBao. Rehash on login if params change. `IPasswordHasher` abstraction supports PBKDF2 verification for imports.
- **Password policy (NIST 800-63B):** min 12 chars, max ≥ 64, no composition rules, no forced periodic rotation (opt-in only), breached-password check against an offline k-anonymity list, history N=5 (configurable), reject username/email/organization-name substrings.
- **Lockout:** progressive. 5 failures per 15 min per account, then lock 15 min doubling to 24 h cap. Per-IP and per-account counters in Valkey (fail-closed), uniform error text and timing (no user enumeration). CAPTCHA/proof-of-work hook is an extension point only.
- **Rate limits (token bucket, per organization + IP / client):** `/connect/token` 60/min/client, `/connect/authorize` 120/min/IP, login 10/min/IP, password reset 5/hour/account, OTP verify 5/10 min/account, admin API 600/min/principal. Returns `429` + `Retry-After`.
- **Cookies:** `__Host-` prefix, `Secure`, `HttpOnly`, `SameSite=Lax` (Strict for admin BFF), idle and absolute lifetimes from organization session policy, rotated on privilege change, bound to session id.
- **CSRF:** antiforgery for cookie-authenticated endpoints, plus `Origin`/`Sec-Fetch-Site` checks. Bearer APIs are exempt.
- **CSP (auth pages):** `default-src 'none'; script-src 'self' 'nonce-…'; style-src 'self' 'nonce-…'; img-src 'self' data: <organization-asset-origin>; connect-src 'self'; frame-ancestors 'none'; form-action 'self' <registered redirect origins>; base-uri 'none'`. Plus HSTS preload-ready, `X-Content-Type-Options`, `Referrer-Policy: no-referrer`, `Permissions-Policy` deny-all.
- **Templates:** Liquid-style sandboxed templates (allow-listed variables and filters, no includes of arbitrary paths), output HTML-encoded, uploads limited to PNG/SVG-sanitized/WEBP with size caps and content-type sniffing, served from a separate asset origin per organization path.
- **Secrets:** client secrets stored as HMAC-SHA-256(peppered) + shown once. TOTP secrets encrypted with an organization data key (AES-256-GCM, key in OpenBao Transit). Recovery codes (10, 80-bit) stored hashed. Federation secrets are in OpenBao KV by reference.
- **Admin hardening:** MFA mandatory for all admin roles, step-up (`max_age=300`) for destructive operations (organization delete, key revoke, secret reveal, break-glass), IP allow-list optional, admin sessions ≤ 8 h absolute.
- **Audit integrity:** `hash = SHA-256(prev_hash ‖ canonical_json(event))` per organization chain, anchor hash exported daily, DB role for the app has `INSERT, SELECT` only on `audit_events` (no UPDATE/DELETE), partition drop only by the retention job role.
- **Redaction:** a typed `[Sensitive]` attribute plus Serilog destructuring policy and a unit-test corpus ("canary" strings such as `Pa55w0rd!`, `eyJ…`, `-----BEGIN`) asserting they never appear in logs, audit or traces.
- **Transport:** TLS 1.2+ (1.3 preferred) at the proxy, HTTP rejected in production, internal hop to Kestrel on loopback or a private network.

### F8. NFR catalogue (seed; each gets a test method and environment in `nfr-catalogue.md`)

| ID | Requirement | Target **(proposed)** | Verified by |
|---|---|---|---|
| NFR-PERF-001 | Authorize+login (password, no MFA) | p95 < 300 ms server time at 100 req/s | k6 load |
| NFR-PERF-002 | Token endpoint (code, refresh, client_credentials) | p95 < 150 ms at 200 req/s | k6 |
| NFR-PERF-003 | Local JWT validation (resource-server library) | p95 < 5 ms; < 50 ms incl. cold JWKS fetch | benchmark |
| NFR-PERF-004 | Admin list endpoints, 1 M-user organization, paged 50 | p95 < 500 ms | k6 + seeded DB |
| NFR-PERF-005 | Organization resolution overhead | < 1 ms p95 (cache hit) | micro-benchmark |
| NFR-SCAL-001 | Reference capacity | 100 organizations / 1 M users total / 200 auth req/s sustained / 1 000 token validations/s | load test report |
| NFR-SCAL-002 | Horizontal scaling | N=3 web instances behind proxy, zero shared in-proc state, linear ±20 % | AC-024 |
| NFR-AVAIL-001 | Auth-path availability | 99.9 % monthly on documented HA topology | SLO dashboards |
| NFR-AVAIL-002 | Degraded modes | Valkey down: logins still work (rate-limit fail-closed per ADR-009 limited to strict mode), OpenBao down: issuance stops immediately (Transit signing, ADR-006); validation and JWKS unaffected | chaos tests |
| NFR-DR-001 | RPO | ≤ 5 min (continuous WAL archiving) | restore drill |
| NFR-DR-002 | RTO | ≤ 1 h full-platform restore incl. OpenBao snapshot | restore drill |
| NFR-DR-003 | Key recovery | Verified quarterly with documented Shamir/unseal ceremony | AC-023 |
| NFR-SEC-001 | ASVS | L2 across the platform, L3 for token/key/session modules | ASVS checklist review |
| NFR-SEC-002 | Dependencies | 0 known critical/high vulns at release, scan on every PR | OSV/Trivy |
| NFR-SEC-003 | Secrets in repo/logs | 0 detections | gitleaks + redaction tests |
| NFR-SEC-004 | Cross-organization | 0 successful cross-organization reads/writes in isolation suite | Isolation.Tests |
| NFR-A11Y-001 | Auth and Account portals | WCAG 2.2 AA | axe-core + manual audit |
| NFR-I18N-001 | Locale support | en at R1, message catalogs and RTL-ready layout, templates per locale | i18n tests |
| NFR-OBS-001 | Telemetry | Every request has trace id + organization id + correlation id, RED metrics per endpoint and organization | dashboard checks |
| NFR-MAINT-001 | Code health | ≥ 80 % line coverage on Domain/Application, 100 % of spec scenarios automated, arch tests green | CI gate |
| NFR-OPS-001 | Upgrade | Zero-downtime rolling deploy with expand/contract migrations, rollback tested | release checklist |
| NFR-LIC-001 | Licenses | 100 % of dependencies on allow-list, SBOM published per release | CI license gate |
| NFR-DATA-001 | Retention | All classes in BRS 9.3 have configurable default and enforced job | integration tests |

### F9. Threat model seed: abuse cases (module specs must cite these)

| ID | Abuse case | Primary controls |
|---|---|---|
| AB-01 | Host header spoofing to reach another organization | Trusted-proxy rule, strict host match, 421 on unknown, no fallback |
| AB-02 | Cross-organization token replay (token from organization A accepted by B) | `iss` per organization, audience validation, `kid` organization-bound JWKS, resource-server lib checks `iss` allow-list |
| AB-03 | IDOR across organizations through admin API IDs | Organization in path, L2/L4 isolation, 404 not 403 for foreign ids |
| AB-04 | Open redirect / redirect-URI confusion | Exact match, no wildcards, `iss` parameter in responses (RFC 9207), logout URI validation |
| AB-05 | Authorization code interception / injection | PKCE `S256` mandatory, single-use short code, bound to client and redirect URI |
| AB-06 | Refresh token theft and replay | Rotation, reuse detection revokes family and session, sender constraint optional (R2 DPoP) |
| AB-07 | Federation mix-up and CSRF on callback | `state` and `nonce` bound to browser session, per-IdP callback URL, issuer check |
| AB-08 | Account takeover via external account linking | Link only after verified ownership (BR-023), no auto-link on unverified email, re-auth to link |
| AB-09 | User enumeration (login, reset, registration) | Uniform responses and timing, rate limits |
| AB-10 | Credential stuffing / brute force | Progressive lockout, IP and account counters, breached password check |
| AB-11 | MFA fatigue / OTP brute force / recovery code abuse | OTP rate limit, single-use, notifications on MFA events, recovery reuse blocked |
| AB-12 | Stored XSS via tenant branding/templates/profile fields | Sandboxed templates, sanitizer, strict CSP, no tenant JS |
| AB-13 | Signing key compromise | Emergency revocation runbook, JWKS removal, session and token invalidation, key-use audit |
| AB-14 | Privilege escalation in admin plane (role self-grant, organization-admin to platform) | Fixed catalogue, grant-ceiling rule (cannot grant more than you hold), built-in roles immutable, step-up |
| AB-15 | Audit tampering or deletion | Append-only role, hash chain, daily anchor, separate retention role |
| AB-16 | SSRF through federation discovery, webhooks, logo URLs | Egress allow-list/deny private ranges, DNS-rebinding-safe fetcher, size/time caps |
| AB-17 | Webhook forgery/replay | HMAC signature with timestamp, per-endpoint secret, replay window |
| AB-18 | Session fixation / CSRF on session endpoints | Session id rotation on auth, antiforgery, `SameSite`, origin checks |
| AB-19 | Tenant resource exhaustion (noisy neighbor) | Per-organization rate and quota limits, bounded queries, job fairness |
| AB-20 | Supply-chain compromise | Pinned versions, lock files, signed images, SBOM, license/vuln gate, reproducible builds target |
| AB-21 | Break-glass abuse | Dual control (two approvers) **(proposed)**, time-boxed, fully audited, user notification |
| AB-22 | Backup theft | Encrypted backups, OpenBao unseal keys separate from data backups |

---

## Part G. Release 1 module specifications (requirements level)

Format per module: **Purpose · Boundary · Requirements (FR-id ⇢ BRS-id) · Key scenarios · Contracts · Events · Notes**. The requirements are in EARS form, abbreviated for the plan. Full Given/When/Then lists are written into each `spec.md`. Contract paths are indicative and will be finalized in `contracts/openapi.yaml`. Admin API base: `/admin/v1`. Account API base: `/account/v1`.

### 000 Platform foundation
- **FR-FND-001** The system shall be a single solution with the module layout in F1 and arch-tests that fail the build on boundary violation. ⇢ §7.1, 7.3, 6.5
- **FR-FND-002** The system shall expose `/health/live`, `/health/ready` (checks PostgreSQL, Valkey, OpenBao, migrations) and shall drain gracefully on SIGTERM (stop accepting, finish in-flight ≤ 30 s). ⇢ §6.3
- **FR-FND-003** All errors shall be RFC 9457 `application/problem+json` with stable `code`, `traceId`, `correlationId`. ⇢ §5.20
- **FR-FND-004** Every request shall have a correlation id (accept `X-Correlation-Id` if well-formed, else generate), propagated to logs, traces, audit, outbound webhooks. ⇢ §5.20, 5.17
- **FR-FND-005** Configuration shall be layered (defaults → file → env → OpenBao), validated at startup (fail fast), no secrets in files. ⇢ §6.5, 5.14
- **FR-FND-006** The pipeline shall provide behaviours: validation, authorization, organization-context, unit-of-work, audit, idempotency. ⇢ §7.2
- **FR-FND-007** The CI shall run build, unit/integration/arch/isolation tests, license gate, vuln scan, secret scan, SBOM, OpenAPI lint and breaking-change diff. ⇢ §6.5, 13.1
- **FR-FND-008** `docker compose up` shall start PostgreSQL, Valkey, OpenBao (dev mode only in dev profile), the web host, worker and an OTel collector, then run migrations. ⇢ §7.4
- **Scenarios:** boundary violation fails arch test; readiness flips unready when PostgreSQL is stopped; SIGTERM during request completes it.

### 001 Organization and tenancy (AC-001/002/003)
- **FR-RLM-001** Create organization with `name`, `slug` (`^[a-z][a-z0-9-]{2,30}[a-z0-9]$`), hostname, template of default policies; slug and hostname must be unique and not reserved or tombstoned. ⇢ RLM-001/006/021/022, BR-002/003/021
- **FR-RLM-002** Provisioning shall be an idempotent saga (create rows → keys → defaults → roles → verify → Active) with compensation. ⇢ §10.1
- **FR-RLM-003** Lifecycle transitions per F3, each requiring a reason and step-up, each audited, each triggering session/token invalidation where specified. ⇢ RLM-003/004/005, BR-020
- **FR-RLM-004** Organization resolution per F2, with negative-lookup caching, unknown host `421`, non-Active refusal. ⇢ §4.3, BR-004/005, AC-003
- **FR-RLM-005** Per-organization settings (password, MFA, session, registration, recovery, allowed origins, issuer, email) with schema version, validation against platform ceilings, optimistic concurrency, change audit with before/after diff (secrets redacted). ⇢ RLM-007/010/011/012/013/017/018
- **FR-RLM-006** Export/import of organization configuration as a versioned JSON/YAML document (no secrets, no users by default), with dry-run diff. ⇢ RLM-020, PLT-015/016
- **FR-RLM-007** Organization statistics read model. ⇢ RLM-019
- **FR-RLM-008** Reserved slug list (platform, admin, api, auth, www, static, health, scim, saml, …) is configurable by platform owner only. ⇢ RLM-021
- **Scenarios:** reserved slug rejected; duplicate hostname rejected; suspend blocks login and token endpoint within cache TTL ≤ 5 s (push invalidation via Valkey pub/sub); cross-organization admin attempt returns 404; delete → slug reserved for configured period.
- **Contracts:** `POST/GET/PATCH /admin/v1/organizations`, `POST /organizations/{id}:suspend|:activate|:archive|:delete|:restore`, `GET/PUT /organizations/{id}/settings`, `POST /organizations:validate-hostname`.
- **Events:** `organization.created`, `organization.status_changed`, `organization.settings_changed`.

### 002 Platform bootstrap and administrators
- **FR-PLT-001** On first start with an empty database the system shall enter *setup mode*, emit a one-time setup token to the console/log (not stored in plaintext), and accept exactly one platform-owner creation request. Afterwards setup mode is permanently disabled. ⇢ PLT-001/004, F-04
- **FR-PLT-002** The Platform Organization shall be created automatically, with the Identity Console registered as its confidential OIDC client (BFF). ⇢ §4.1
- **FR-PLT-003** Platform administrators: invite, role-assign (owner/admin/security/auditor), disable. Platform owner count ≥ 1 at all times. MFA required. ⇢ PLT-004, SEC-016
- **FR-PLT-004** Global settings, security policy ceilings, maintenance mode (read-only API + banner; auth continues unless `hard` mode), feature flags. ⇢ PLT-005/006/012/014
- **FR-PLT-005** System health and component status view. ⇢ PLT-013
- **FR-PLT-006** Platform dashboard statistics. ⇢ PLT-002
- **FR-PLT-007** Break-glass: time-boxed, dual-approved, audited access grant to an organization's user data. ⇢ F-09
- **Scenarios:** second setup attempt rejected; token expires 15 min; removing last owner rejected; organization admin cannot call platform endpoints (BR-019).

### 003 Notifications (email in R1; SMS interface only)
- **FR-NTF-001** Provider abstraction `INotificationChannel` (SMTP implemented with MailKit, MIT). Per-organization SMTP override with platform default. SMTP credentials stored as vault references. ⇢ 5.18, PLT-011, RLM-009
- **FR-NTF-002** Delivery through the outbox with retry (exponential backoff, max 8 attempts, dead-letter), status tracking, idempotent on `(template, subject, dedupe_key)`. ⇢ 5.18
- **FR-NTF-003** Template engine: sandboxed, localized (fallback chain `locale → organization default → en`), versioned. System templates for verification, reset, login alert, MFA change, suspension, security alert. ⇢ 5.18, 5.19
- **FR-NTF-004** Notification history (metadata only, **no tokens/links retained after expiry**). ⇢ 5.18
- **Scenarios:** SMTP down → retried then dead-lettered with alert; template with disallowed variable rejected at save; reset link never present in stored history.

### 004 Users and credentials (AC-010/011)
- **FR-USR-001** CRUD, search (prefix, email, status, attribute filters, cursor paging), activate/deactivate/suspend/archive/delete/restore per F3 state machine, optimistic concurrency. ⇢ USR-002/009/012/013, §5.3
- **FR-USR-002** Self-registration when organization policy allows. Flow: validate → create `Pending` → send verification (single-use, 24 h, hashed token) → on verify, `Active` or `PendingApproval` per policy. Resending is rate-limited. ⇢ USR-001/004/018, §10.3
- **FR-USR-003** Password policy (F7), change (requires current password or recent auth), reset via emailed single-use token (1 h, hashed, invalidated by password change), history, optional expiry, `must_change`. Reset revokes all sessions and refresh tokens (configurable). ⇢ USR-006/007, SEC-002/003
- **FR-USR-004** Lockout and unlock (automatic expiry or admin unlock). ⇢ USR-008, SEC-013
- **FR-USR-005** Profile and custom attributes: organization-defined attribute schema (type, required, validation, visibility `user-editable|admin-only`), included in tokens only via explicit claim mappers. ⇢ USR-003/011/014
- **FR-USR-006** Email/phone change requires verification of the new value, notifies the old, keeps old valid until confirmed. ⇢ §5.3
- **FR-USR-007** Import (CSV/JSON, up to 10 k rows per job, async, dry-run, per-row error report, password hash import for Argon2/PBKDF2/bcrypt with rehash on login) and export (authorized, audited, async). ⇢ USR-010, BR-024
- **FR-USR-008** Bulk operations (suspend, delete, assign role/group) with per-item result. ⇢ USR-017
- **FR-USR-009** Account deletion: self-request → grace 14 d **(proposed)** → anonymize (PII removed, tombstone retained) → emit `user.deleted`. Data-subject export of personal data. ⇢ USR-013, §8.3, F-10
- **FR-USR-010** Account activity history (own and admin view). ⇢ USR-015
- **Scenarios:** uniform response for reset on unknown email; reused reset token rejected; suspended user rejected at login, at token refresh and at introspection (BR-012); duplicate verified email in same organization rejected, same email in another organization allowed.
- **Events:** `user.created|updated|disabled|suspended|deleted|password_changed`.

### 005 Units and groups
- **FR-ORG-001** CRUD units with parent hierarchy (max depth 5 **(proposed)**, acyclic), status, unit administrators. ⇢ §5.4
- **FR-ORG-002** Membership with roles, invitations (email, single-use, expiring, bound to email), removal. A user may belong to multiple units in one organization subject to unit policy. ⇢ §5.4
- **FR-ORG-003** Groups (organization- or unit-scoped), nested groups when enabled in organization settings (cycle prevention, depth ≤ 5), membership resolution cached with invalidation. ⇢ §5.4
- **FR-ORG-004** Group-based role and application assignment. ⇢ §5.4
- **FR-ORG-005** Unit-level security policies (stricter MFA, allowed auth methods) that can only **tighten** organization policy. ⇢ §5.4
- **Scenarios:** unit admin cannot see other units' members; cycle creation rejected; deleting a unit with members requires explicit strategy (`reassign|remove|block`).

### 006 Key lifecycle (AC-018/019)
- **FR-KEY-001** Generate signing keys (ES256/RS256/EdDSA) and encryption keys per organization, per F3, with private material held in OpenBao (per ADR-006 outcome). Public JWK stored in DB. ⇢ §5.14, RLM-015/016
- **FR-KEY-002** `Publish` active + retiring public keys at `/{organization}/.well-known/jwks` (`Cache-Control` max-age ≤ 5 min, `kid` stable). Private keys are never returned by any API or log (BR-018). ⇢ §5.14
- **FR-KEY-003** Automated rotation by policy (age or schedule), with overlap, manual rotation on demand, scheduled activation/expiry dates. Rotation is an idempotent, resumable job. ⇢ §10.5, PLT-010
- **FR-KEY-004** Emergency revocation: immediate state change to `Revoked`, JWKS update, `kid` deny-list in Valkey, invalidation of dependent sessions/tokens (option), security event and notification, runbook link. Requires step-up and dual approval for platform-level keys. ⇢ §10.5, AB-13
- **FR-KEY-005** Key usage audit (sign counts, last used, failures) and key report. ⇢ §5.14, §12
- **FR-KEY-006** Data-protection keys (ASP.NET Data Protection key ring) persisted to PostgreSQL, encrypted by OpenBao Transit. ⇢ §5.14
- **FR-KEY-007** Backup/recovery documented and tested (OpenBao raft snapshot + unseal share ceremony, PostgreSQL backup). ⇢ AC-023
- **Scenarios:** rotate while 1 000 requests/s — zero failed validations; tokens signed by `Retiring` key still validate; after revoke, tokens by that key are rejected within JWKS TTL and by introspection immediately; OpenBao unavailable → cached signing keys used up to TTL, then issuance returns 503 (no weak fallback).

### 007 OIDC/OAuth protocol (AC-004–009, 019)
- **FR-OID-001** Discovery and JWKS per organization (issuer = organization host), with metadata reflecting only enabled features. ⇢ AC-004
- **FR-OID-002** Authorization Code + PKCE (S256 only), confidential Authorization Code, Client Credentials, Refresh Token with rotation + reuse detection. Implicit and ROPC unavailable. ⇢ §5.7, AC-005–008
- **FR-OID-003** Endpoints: authorize, token, userinfo, introspection, revocation, end-session; device and PAR per spike S1 outcome (R1.1). ⇢ §5.7
- **FR-OID-004** Claims: standard claims by scope, custom claim mappers (user attribute, role, group, static, expression-free), audience from resource indicators. ⇢ §5.7, 5.9
- **FR-OID-005** Per-application and per-organization token configuration within ceilings (F6). ⇢ §5.7 "Token configuration"
- **FR-OID-006** Validation of requests: exact redirect URI, `response_type`/`grant_type` allowed for client, scope allowed for client, `resource` allowed, PKCE for public clients, `iss` response parameter. ⇢ BR-008/009, SEC-005/006/007
- **FR-OID-007** Revocation checks: disabled app (BR-011), suspended user (BR-012), revoked session, consent revoked (BR-022), deny-listed `kid`. ⇢ BR rules
- **FR-OID-008** Token storage via OpenIddict stores with organization column, pruning job per retention policy, audit of issue/revoke (hashes/ids only, never token values). ⇢ §5.7, §9.3
- **FR-OID-009** Resource-server helper package `Synvro.ResourceServer` (validation of signature, `iss` allow-list, `aud`, lifetime, with cached JWKS and `kid`-miss refresh), published as a NuGet from the repo. ⇢ AC-009
- **Conformance:** OpenID Foundation conformance suite (Basic OP, Config OP, Dynamic-less), plus a test SPA and a confidential web app in `tests/Conformance.Tests`.

### 008 Applications and scopes/resources
- **FR-APP-001** Register/edit/delete/activate/deactivate apps by type (web, SPA, native, mobile, M2M, service, API/resource) with type-based defaults and locked-down options (SPA/native cannot have secrets, M2M cannot use user flows). ⇢ §5.8, §10.2
- **FR-APP-002** Client credentials: secret (shown once; HMAC stored), `private_key_jwt` (registered JWKS or JWKS URI with SSRF-safe fetch), rotation with overlap, expiry, revocation. mTLS only if S1 confirms support. ⇢ §5.8, BR-010
- **FR-APP-003** Redirect URIs, post-logout URIs, allowed CORS origins: validated (https only except loopback/native schemes), no wildcards, per-organization. CORS is evaluated per application from `Origin`. ⇢ SEC-005, RLM-017
- **FR-APP-004** Per-application policies: MFA required, allowed auth methods, token lifetimes (≤ organization ceilings), consent mode, session limits, group/role access requirement ("assignment required"). ⇢ §5.8, BR-015
- **FR-APP-005** Scopes: CRUD, display names/descriptions (localized), consent-required flag, claim mappings, scope-to-permission and resource/audience mapping. Built-in scopes protected. ⇢ §5.9
- **FR-APP-006** Application usage and authentication history views. ⇢ §5.8
- **FR-APP-007** Synchronization between `apps` and OpenIddict rows is transactional and verified by a reconciliation job. ⇢ §7.3
- **Scenarios:** secret never retrievable after creation; rotation allows both for overlap; disabled app cannot obtain tokens (incl. refresh); redirect URI with trailing-slash difference rejected.

### 009 Authentication flows and Auth Portal (AC-010–012)
- **FR-AUT-001** Login by username or email + password with organization policy; generic errors; progressive lockout (004). ⇢ §5.5
- **FR-AUT-002** Authentication pipeline as ordered, policy-driven steps (primary → MFA → step-up) producing `acr`/`amr`. Step requirements come from organization, unit, app and group policy (strictest wins). ⇢ BR-015, §5.5
- **FR-AUT-003** SSO via organization session cookie, `prompt`, `max_age`, `login_hint`, `acr_values` handling per OIDC Core. ⇢ §5.5
- **FR-AUT-004** Logout: RP-initiated, back-channel logout (OIDC Back-Channel Logout 1.0, R1), front-channel optional; global logout revokes organization session and linked refresh tokens. ⇢ §5.5, 5.11
- **FR-AUT-005** Registration, forgot/reset password, verify email, consent and error pages: server-rendered, localized, accessible, strict CSP, per-organization theme tokens (colors, logo) applied via CSS variables only. ⇢ §8.2, 5.19
- **FR-AUT-006** Login notifications for new device/location, and anomaly flag for later R2/R3 scoring. ⇢ §5.5
- **FR-AUT-007** Re-authentication and step-up endpoint for Console and Account portal sensitive actions. ⇢ §5.5
- **FR-AUT-008** External IdP buttons rendered from 014. Phone/SMS OTP are not in R1. ⇢ §5.5
- **Scenarios:** MFA required by app but not organization → challenge shown; uniform failure for unknown user; `prompt=none` without session returns `login_required`; back-channel logout delivered with retry.

### 010 MFA/TOTP and recovery (AC-012)
- **FR-MFA-001** TOTP enrollment (RFC 6238, SHA-1/6 digits/30 s default for app compatibility, window ±1), QR via `otpauth://` URI generated server-side, confirmation required before activation. Secret encrypted at rest. ⇢ §5.6
- **FR-MFA-002** Replay protection: a TOTP time-step is accepted once per user. Failed attempts rate-limited, lock on threshold. ⇢ AB-11
- **FR-MFA-003** Recovery codes: 10 single-use codes shown once, regenerate invalidates old, each use audited and notified. ⇢ §5.6, AC-012
- **FR-MFA-004** Enforcement by organization, application and group. Admin reset (step-up, audited, user notified). Removal requires re-auth. ⇢ §5.6
- **FR-MFA-005** Trusted-device ("remember this browser") using **server-issued signed token bound to session policy and user**, max 30 d **(proposed)**, revocable, and not treated as proof of ownership of a device (per §5.11 note). ⇢ §5.6, 5.11
- **FR-MFA-006** Email OTP (R1.1) as secondary factor with rate limits. Other methods (SMS OTP, passkeys) are slotted via `IAuthenticator` extension point. ⇢ §5.6
- **FR-MFA-007** MFA audit history. ⇢ §5.6

### 011 Sessions and devices (AC-016)
- **FR-SES-001** Server-side sessions in PostgreSQL with a Valkey cache. Created at authentication, rotated on privilege change, carrying `auth_time`, `amr`, `acr`. ⇢ §5.11
- **FR-SES-002** Organization policies: idle timeout, absolute lifetime, concurrent-session limit with strategy (`block|evict-oldest`), remember-me. ⇢ §5.11
- **FR-SES-003** List sessions (own, admin), device/browser parsed from User-Agent, approximate location from IP **only when a local offline GeoIP database is configured** (no third-party lookup), revoke one/all, logout everywhere. Revocation propagates to refresh tokens and back-channel logout. ⇢ §5.11, BR-013
- **FR-SES-004** Unusual-session flag (new device fingerprint hash + IP network + UA) and new-login notification. ⇢ §5.11
- **FR-SES-005** Device registration is optional in R1; where present it uses a server-issued enrollment credential with a public key and proof-of-possession signature, never a client-generated identifier alone. ⇢ §5.11
- **Scenarios:** revoke → next token refresh fails, SSO cookie invalid, back-channel logout sent; concurrent limit evicts oldest; idle expiry honoured across instances.

### 012 Consent
- **FR-CNS-001** Consent screen listing requested scopes with localized descriptions. Records **granted** scopes, distinct from requested. ⇢ §5.15
- **FR-CNS-002** Modes per app: `implicit` (first-party), `required`, `explicit-every-time`; remembered with expiry. Incremental consent for newly requested scopes only. ⇢ §5.15
- **FR-CNS-003** User view/revoke consent in Account Portal and admin review/revoke. Revocation revokes dependent refresh tokens and authorizations (BR-022). ⇢ §5.15
- **FR-CNS-004** Consent reports by app and by user. ⇢ §5.15

### 013 Authorization (RBAC + basic ABAC) (AC-014/015)
- **FR-AZ-001** Roles, permissions, hierarchy, assignments (user/group, scoped organization/org/app), resolution API for token claims (`roles`, `permissions` claims with size guard, and a `groups` claim option). ⇢ §5.10
- **FR-AZ-002** Control-plane authorization (admin catalogue, built-in roles, grant-ceiling rule) enforced in the application-layer pipeline for every command and query. ⇢ SEC-016, BR-019, AB-14
- **FR-AZ-003** ABAC engine per F5: validated schema, deterministic evaluation, time budget, versioned lifecycle (draft/test/publish/rollback), simulation endpoint, decision log. ⇢ §5.10
- **FR-AZ-004** `evaluate` API for resource servers, authenticated with client credentials and an `authz.evaluate` scope, organization-bound, rate-limited. ⇢ §5.10
- **FR-AZ-005** Policies are organization-isolated, and no policy can reference another organization's attributes (validated at publish). ⇢ §5.10 "Prevent cross-organization policy leakage"
- **Scenarios:** same-department read allowed, different-department denied, absence of attribute denies, explicit deny overrides allow, rollback restores previous behaviour, cross-organization resource attribute ignored.

### 014 OIDC federation (AC-017)
- **FR-FED-001** Register external OIDC IdP (discovery or manual), client auth `client_secret_basic|post` or `private_key_jwt`, scopes, PKCE, claim/attribute mappers, default role/group mapping. Templates for Google, Microsoft Entra ID, generic OIDC, another Synvro. ⇢ §5.12
- **FR-FED-002** Login via IdP (authorization code + PKCE, `state`/`nonce`, issuer and `aud` validation, signature via cached JWKS, `iss` param check). ⇢ §5.12, AB-07
- **FR-FED-003** First-login handling per organization policy: `link-existing-after-verified-email` (requires local verification or re-auth), `create`, `deny`. Never auto-link on an unverified claim. ⇢ BR-023, AB-08
- **FR-FED-004** Link/unlink external accounts (user and admin), refuse unlink of the last credential. ⇢ §5.12
- **FR-FED-005** Federation outbound HTTP through the SSRF-safe fetcher with timeouts and size caps. ⇢ AB-16
- **FR-FED-006** Identity-provider-initiated claims never override protected local attributes unless mapped explicitly. ⇢ §5.12
- **Scenarios:** replayed callback rejected; email-claim unverified → no link; IdP key rotation handled via JWKS refresh; IdP outage shows localized error and local login still works.

### 015 Audit and security events (AC-020)
- **FR-AUD-001** Audit every event class in BRS 5.17, with actor, target, organization, outcome, IP, UA hash, correlation id, redacted data. Written in the same transaction as the change (outbox-backed for async handlers). ⇢ BR-014, SEC-017
- **FR-AUD-002** Integrity per F7 and verify endpoint `POST /audit/v1/verify?from&to` returning chain status. ⇢ §5.17
- **FR-AUD-003** Search/filter by user, application, event, outcome, time, correlation id with cursor paging. Export CSV/JSON (async, authorized, audited). ⇢ §5.17, §12
- **FR-AUD-004** Retention by class with legal-hold override, partition-drop job, and per-organization configuration within platform floors. ⇢ §9.3
- **FR-AUD-005** Security events (failed login bursts, refresh reuse, key events, admin anomalies) with severity, and surfaced in Console. Notifications to organization security admins. Detection rules beyond basic thresholds are in R2. ⇢ §5.17
- **FR-AUD-006** Redaction corpus tests (NFR-SEC-003, BR-025). ⇢ BR-025
- **Scenarios:** privileged action produces exactly one audit event, in the same transaction (rollback removes it); tamper test flips a byte and verify reports the chain break; auditor role is read-only and organization-scoped.

### 016 Management API and platform services (§5.20)
- **FR-API-001** REST + OpenAPI 3.1 documents generated from code and diffed in CI. Versioned by URL (`/v1`). Deprecation headers and a documented policy. ⇢ §5.20
- **FR-API-002** Authentication via OIDC bearer tokens (admin API) with scopes + control-plane authorization. API keys are **not** provided. Integration credentials are OAuth clients. ⇢ §5.20
- **FR-API-003** Cursor pagination, filtering and sorting on allow-listed fields, `Idempotency-Key` on POST create/transition (24 h window, request-hash match). ⇢ §5.20
- **FR-API-004** Rate limiting (F7) with per-principal and per-organization quotas, usage counters exposed as metrics. ⇢ SEC-012
- **FR-API-005** Outbound webhooks: per-organization endpoints, event subscriptions, HMAC-SHA256 signature with timestamp, retry with backoff, dead-letter and manual replay, SSRF-safe delivery, secret rotation. ⇢ §5.20
- **FR-API-006** Config export/import contract and platform feature flags API. ⇢ PLT-014/015/016
- **FR-API-007** Reporting endpoints and CSV/JSON export, with PDF via a headless-free .NET PDF library chosen by license review (QuestPDF is **community-license, not OSI**, so it's excluded. Prefer PdfSharp/MigraDoc MIT or generate from HTML via an OSS renderer). ⇢ §12

### 017 Identity Console (React)
- **FR-CON-001** The Console is a static SPA behind a BFF: it holds no tokens, uses the `__Host-` session cookie, and has antiforgery on mutating calls. ⇢ ADR-007, SEC-004/008
- **FR-CON-002** Navigation per §8.1, but **menu items and routes are generated from the effective permission set** returned by `/admin/v1/me/capabilities`. The server remains the sole authority. ⇢ §8.1
- **FR-CON-003** Organization switcher with explicit context banner, so every screen shows which organization is being administered. ⇢ AB-03
- **FR-CON-004** Screens (R1): dashboard, organizations, organization settings, users, units, groups, applications, scopes, roles/permissions, policies, IdPs, sessions, keys, security events, audit, notifications, platform settings, health. Destructive operations require typed confirmation and step-up. ⇢ §8.1
- **FR-CON-005** UX standards: Radix primitives + Tailwind tokens, keyboard-accessible, WCAG 2.2 AA, i18n-ready, error boundary with correlation id display, optimistic concurrency conflict UI. ⇢ NFR-A11Y-001
- **FR-CON-006** API client generated from OpenAPI (no hand-written fetch types). Playwright e2e suite for core flows. ⇢ §6.5

### 018 Account Portal
- **FR-ACC-001** Profile view/edit, change password, MFA management, sessions list/revoke, consents list/revoke, login history, linked accounts, data export request, account deletion request. Passkey section appears when 100 ships. ⇢ §8.3
- **FR-ACC-002** Same BFF and CSP posture as the Console, served on the organization host under `/account`. Sensitive actions require recent authentication (`max_age`). ⇢ §8.3

### 019 Branding and templates (R1.1)
- **FR-BRD-001** Theme tokens (colors, font from an allow-list or self-hosted upload, logo, favicon, background), terms/privacy links, messages per locale. ⇢ §5.19
- **FR-BRD-002** Email template editing with preview, sandboxed rendering, sanitizer, per-organization asset storage (path-scoped, content-type validated, size capped). ⇢ AB-12
- **FR-BRD-003** No tenant JavaScript, ever. CSP is not relaxable per organization. ⇢ §5.19

### 020 Reporting and dashboards
- **FR-RPT-001** Pre-aggregated counters (users, active users, logins by outcome, MFA adoption, tokens issued/revoked, registrations) via hourly rollups and organization-scoped queries. ⇢ §5.21
- **FR-RPT-002** Reports in §12 as CSV/JSON in R1 and PDF in R1.1, async with download link, authorized and audited. ⇢ §12

### 021 Operations
- **FR-OPS-001** Deployment guides for single-VPS Compose and Dokploy, with HAProxy/Nginx examples (TLS, trusted proxies, HSTS, request limits). ⇢ §7.4
- **FR-OPS-002** PostgreSQL backup (base backup + WAL archiving), OpenBao raft snapshots, Valkey persistence guidance, **restore drill script**, and documented RPO/RTO. ⇢ AC-023
- **FR-OPS-003** Observability pack: OTel collector config, Prometheus scrape and alert rules (auth failure spike, refresh-reuse, key age, outbox lag, DLQ depth, readiness), optional Grafana dashboards as JSON. ⇢ §6.3
- **FR-OPS-004** Runbooks: key compromise, organization restore, OpenBao sealed, Valkey outage, PostgreSQL failover, mass lockout, DLQ drain, upgrade/rollback. ⇢ SEC-018/020
- **FR-OPS-005** Multi-instance verification: three web instances plus a worker passing the full integration suite (AC-024). ⇢ AC-024

---

## Part H. Release 2 and 3 outlines (spec.md outline only in this run)

| Module | Key requirements to carry forward | Dependencies and open questions |
|---|---|---|
| 100 Passkeys | Registration/authentication via fido2-net-lib (MIT), discoverable credentials, multiple per user, attestation policy (`none` default), user verification, revoke, passkey-only policy, recovery path (not weaker than the strongest factor) | RP ID per organization hostname (**organization host change would invalidate passkeys**, which needs a policy and a warning), 009/010 extension points |
| 101 SCIM 2.0 | `/scim/v2` Users/Groups/ServiceProviderConfig/ResourceTypes/Schemas, filter/pagination/PATCH/bulk, idempotency by `externalId`, per-organization bearer credential (OAuth client), mapping, provisioning log | Interop suites against Entra ID and Okta test tenants, filter grammar parser (custom) |
| 102 Advanced ABAC | Policy testing at scale, decision explanations, OPA sidecar adapter behind `IPolicyEngine` | OPA license/deployment, latency budget |
| 103 Security monitoring | Credential-stuffing and abnormal-token detection rules, alert routing, incident records | Needs R1 security-event schema stability |
| 200 SAML 2.0 | IdP and SP, metadata, signed/encrypted assertions, SLO, cert rotation, SAML→OIDC bridge | **Library/licensing spike first** (ADR-017) |
| 201 Advanced federation | Cross-organization trust (explicit, audited), identity brokering chains | Isolation proof obligations (BR-006) |
| 202 Risk-based auth | Scoring from device, geo, velocity, impossible travel, adaptive step-up | Privacy impact assessment, needs offline GeoIP |

---

## Part I. Milestones and delivery plan (solo + AI agents)

Each milestone has an exit gate. Estimates are relative effort (S ≈ days, M ≈ 1–2 wks, L ≈ 3–4 wks, XL ≈ 5+ wks) for one developer using AI agents, **(proposed)**, to be validated after M0.

| M | Name | Scope | Exit gate | Size |
|---|---|---|---|---|
| M0 | Spikes and foundations | S1–S4 write-ups and prototypes. Module 000 (solution, CI, Compose, arch tests, error model, observability) | ADR-003/006/007 accepted. CI green with license, vuln, secret, arch gates. `docker compose up` works | L |
| M1 | Tenancy core | 001 + 002 (organization resolution, RLS, bootstrap, platform admins) + isolation test harness | AC-001/002/003 pass. Isolation suite wired as a reusable fixture | L |
| M2 | Identity core | 004 + 003 + 015 (users, credentials, notifications, audit write path) | AC-010/011/020 pass. Redaction corpus green | XL |
| M3 | Keys and protocol | 006 + 007 + 008 (+ basic 009 login page) | AC-004–009/018/019 pass. OIDF conformance (Basic OP) passes. Rotation under load test | XL |
| M4 | Authn depth | 009 full, 010, 011, 012 | AC-012/016 pass. Session/cookie security test | L |
| M5 | Authorization and units | 013 + 005 | AC-014/015 pass. Policy lifecycle demo | L |
| M6 | Federation | 014 | AC-017 pass with Google, Entra ID and a second Synvro | M |
| M7 | Console and Account Portal | 016 remainder + 017 + 018 + 020 core | E2E flows pass. A11y audit pass. Every admin API has a Console path | XL |
| M8 | Hardening and operations | 021, security acceptance (§13.1), load tests, restore/key-recovery drills, pen-test of isolation | AC-023/024/025 pass. All §18 criteria met. **Release 1 candidate** | L |
| M9 | R1.1 | 019, device flow, email OTP, PDF reports, SMS interface | Per-feature gates | M |

Critical path: M0 spikes → M1 → M3. Console (M7) can start progressively once the first admin API lands (contract-first).

### I1. Example `tasks.md` shape (module 001, first slice; illustrates granularity)

```
Phase 1 Setup
T001 Create module projects Synvro.Modules.Organizations.{Contracts,Domain,Application,Infrastructure,Api} + register in host  [done-check: dotnet build; arch tests green]
T002 [P] Add Organization, OrganizationDomain aggregates + status state machine unit tests (F3)   [FR-RLM-003]
Phase 2 Foundational
T003 Add organizations schema migration + RLS policy + app DB role                          [FR-RLM-004; NFR-SEC-004]
T004 Test: RLS returns zero rows when app.organization_id unset (Testcontainers)            [S3 result]
T005 Implement OrganizationContext + SET LOCAL interceptor                                  [T004 passes]
Phase 3 US1 Platform admin creates an organization  (priority P0)
T006 Test: create organization happy path + reserved slug + duplicate hostname (integration)
T007 Implement CreateOrganizationCommand + handler + validators                              [FR-RLM-001]
T008 Implement provisioning saga with compensation tests                              [FR-RLM-002]
T009 POST /admin/v1/organizations endpoint + OpenAPI + problem codes                        [contract test]
T010 Audit + outbox events organization.created                                              [FR-AUD-001]
Checkpoint: quickstart.md step "create organization via curl" works
```

---

## Part J. Traceability seed (BRS ID → owning spec; full row-level CSV generated in the pack)

| BRS items | Owning spec | Release |
|---|---|---|
| PLT-001/004/005/006/010/011 | 002, 006, 003 | R1 |
| PLT-002/007/008/009/013 | 002, 015, 020 | R1 (008/009 basic) |
| PLT-012/014/015/016 | 002, 016, 001 | R1 |
| RLM-001–007, 010–013, 015–018, 021 | 001 (+006 for 015/016) | R1 |
| RLM-008/009/014/019/020/022 | 019, 003, 014, 020, 001 | R1.1 / R1 |
| USR-001–009, 012–014 | 004 | R1 |
| USR-010/011/015/017/018 | 004 | R1 |
| USR-005, USR-016 | 004 | R1.1 / R2 |
| Unit/Group §5.4 | 005 | R1 |
| §5.5 methods: password, TOTP, recovery, OIDC login | 009, 010, 014 | R1 |
| §5.5 Email OTP, Phone OTP, SMS OTP | 010 | R1.1 / R2 |
| §5.5 WebAuthn | 100 | R2 |
| §5.5 SAML Login | 200 | R3 |
| §5.5 Risk-based auth | 202 | R3 |
| §5.7 flows | 007 | R1 (Device R1.1, Token Exchange R2+ pending S1) |
| §5.8/5.9 | 008 | R1 |
| §5.10 RBAC/basic ABAC | 013 | R1 |
| §5.10 advanced | 102 | R2 |
| §5.11 | 011 | R1 |
| §5.12 | 014 / 201 | R1 / R3 |
| §5.13 | 200 | R3 |
| §5.14 | 006 | R1 |
| §5.15 | 012 | R1 |
| §5.16 SCIM | 101 | R2 |
| §5.17 | 015 / 103 | R1 / R2 |
| §5.18 | 003 | R1 |
| §5.19 | 019 | R1.1 |
| §5.20 | 016 | R1 |
| §5.21, §12 | 020 | R1 / R1.1 |
| SEC-001–020 | Constitution, security-baseline, per-module | R1 |
| BR-001–025 | Mapped individually in `traceability.csv` (e.g., BR-008→007/008, BR-012→004/007, BR-017→007/011, BR-022→012/007, BR-023→014) | R1 |
| AC-001–025 | `test-strategy.md` maps each AC to a milestone gate (AC-021 → M-R2, AC-022 → M-R3) | R1/R2/R3 |

Note: AC-021 (SCIM) and AC-022 (SAML) are **not** R1 acceptance criteria. The BRS lists them as pre-production acceptance, which conflicts with its own release table (F-01). The pack marks them as release-specific gates.

---

## Part K. Definition of Done (applies to every task and every module)

**Task DoD:** failing test written first and now passing, code reviewed against the constitution checklist, no new analyzer warnings, no secrets in logs (redaction tests), migrations forward-only and reversible by expand/contract, OpenAPI updated and diff-checked, audit and metrics added for privileged operations.

**Module DoD:** every FR has an automated scenario, isolation suite covers all organization-scoped endpoints, threat-model abuse cases cited by the module have tests, `quickstart.md` runs end to end on a clean Compose stack, runbook notes added, `traceability.csv` rows set to *verified*, dependency inventory updated.

**Release DoD (R1):** all §18 criteria, NFR targets met in a load-test report, ASVS L2 checklist signed off, independent isolation verification (external or structured self-review with a documented attack log), key-recovery and restore drills recorded, SBOM and signed images published, administrator, developer and operations documentation complete.
