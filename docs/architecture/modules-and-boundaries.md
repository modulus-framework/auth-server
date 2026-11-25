# Modules and boundaries

> **Status:** Baseline · **Last updated:** 2026-11-19 · **Source:** spec-pack-plan.md, Parts F1, D
> Values marked *(proposed)* are recommended defaults awaiting owner confirmation (see `docs/requirements/open-questions.md`).

## 1. Solution structure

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
- Each module owns its **PostgreSQL schema** (`core`, `quartz`, `organizations`, `platform`, `api`, `users`, `units`, `authn`, `mfa`, `authz`, `apps`, `protocol`, `keys`, `sessions`, `consent`, `federation`, `audit`, `notify`, `branding`, `reporting`). Cross-schema FKs are forbidden. Cross-module reads go through Contracts or an explicit read-model.
- Cross-module side effects use **integration events via the transactional outbox**, never direct calls inside a transaction.

## 2. Module catalogue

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

## 3. Allowed dependencies (Contracts only)

| Module | Owned schema | May depend on (Contracts) |
|---|---|---|
| 000 platform-foundation | core (outbox, consumed events) and quartz (job store); no business schema | none |
| 001 organization-tenancy | organizations | none |
| 002 platform-bootstrap | platform | 001, 004, 013 |
| 003 notifications | notify | 001 |
| 004 users-credentials | users | 001, 003 |
| 005 units-groups | units | 004 |
| 006 key-lifecycle | keys | 001 (event contracts only) |
| 007 oidc-protocol | protocol | 001, 004, 006, 008, 011, 012, 013 |
| 008 applications-scopes | apps | 001 |
| 009 authentication-flows | authn (login_attempts, login_challenges) | 004, 007, 010, 011, 013 |
| 010 mfa-totp | mfa (authenticators, recovery_codes, trusted browsers) | 004, 003 |
| 011 sessions-devices | sessions | 004 |
| 012 consent | consent | 004, 008 |
| 013 authorization | authz | 001, 004, 005 |
| 014 oidc-federation | federation | 004, 009 |
| 015 audit-security-events | audit | 001 (consumes events from all modules) |
| 016 management-api | api (webhooks, deliveries, idempotency keys, report jobs; feature flags stay in 002) | 001, 013, 015 |
| 017 identity-console | (none; static SPA + BFF) | 016 |
| 018 account-portal | (none; static SPA + BFF) | 016, 004, 010, 011, 012, 014 |
| 019 branding-templates | branding (template text stays in 003 `notify`, edited via 003 Contracts) | 001, 003 |
| 020 reporting-dashboards | reporting (counters; supplies report generators to 016; reads audit data via 015 Contracts only) | 015 |
| 021 operations | (none) | none |

The table above is a **DAG**. The following rules keep it one; changing a row must keep it acyclic (check before editing).

| Former cycle | Resolution |
|---|---|
| 001 ↔ 006 / 013 | 001 owns the provisioning event contract `organization.provisioning_step_completed` (`step` = `keys` \| `rbac-defaults`). 006 and 013 depend on 001 Contracts and publish it; 001 consumes only its own event type and never references 006 or 013. The names `keys.organization_keys_ready` and `rbac.defaults_seeded` identify the steps. |
| 004 ↔ 013 (and 005 → 013, 013 → 005) | Enforcement is not a module call: the authorization pipeline behaviour (FND-006 / FR-AZ-002) lives in `BuildingBlocks.Application` with an `IPermissionAuthorizer` abstraction and permission declarations on commands. 013 implements it and is the only consumer of user and group data (013 → 004, 005). 004 and 005 therefore do not depend on 013. Role assignment for users or groups is done by 013, reacting to their events. 002 may call 013 Contracts (013 never depends on 002). |
| 007 ↔ 011 | 007 depends on 011 Contracts (`ISessionReader`, `ISessionClientRegistrar`). 011 does not reference 007: revoking a session publishes `session.revoked`, 007 consumes it to revoke the token family, and 007 also checks session state on every token use (FR-OID-007). |
| 009 ↔ 014 | 014 is an authentication-method extension and depends on 009 (same direction as 200 SAML; passkeys, phone OTP and push depend on 010, which owns the authenticator contract). 009 exposes `IExternalLoginProvider` (button catalogue) and `ILoginCompletion` in its Contracts; 014 implements the first and calls the second. 009 does not reference 014. |

Provisioning (001) raises `organization.provisioning_requested` and waits for the `organization.provisioning_step_completed` steps; it never calls 006 or 013. Event consumers are idempotent (ADR-011).
