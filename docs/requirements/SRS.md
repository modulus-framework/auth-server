# Software Requirements Specification (SRS) — Synvro Identity

**Version:** 1.0 draft · **Date:** 2026-11-19 · **Baseline:** BRS v1.0 + amendments in [`BRS-v1.1.md`](BRS-v1.1.md)

This SRS is the system-level layer between the BRS (what the business needs) and the module specs in `specs/` (what each module must do). Module-level requirements live in each `specs/NNN-*/spec.md`.

## 1. Purpose and scope

Synvro Identity is a self-hosted, multi-organization IAM platform: it authenticates people and services, issues OAuth 2.0 / OIDC tokens through OpenIddict, administers users, units, applications, roles and policies, federates external identity providers, and records an audit trail. Scope per release is in [`release-roadmap.md`](release-roadmap.md); exclusions are BRS §15.

## 2. System context

```mermaid
flowchart LR
  EU[End user] -->|browser| AUTH[Synvro Auth host<br/>login, consent, OIDC endpoints]
  EU -->|browser| ACC[Account Portal]
  ADM[Administrator] -->|browser| CON[Identity Console]
  APP[Client applications<br/>SPA / web / mobile / services] -->|OIDC / OAuth 2.0| AUTH
  API[Resource servers / ERP APIs] -->|JWKS, introspection, authz.evaluate| AUTH
  AUTH --> FED[External IdPs<br/>Google, Entra ID, other Synvro]
  AUTH --> SMTP[SMTP server]
  AUTH --> PG[(PostgreSQL)]
  AUTH --> VK[(Valkey)]
  AUTH --> OB[(OpenBao)]
  CON --> AUTH
  ACC --> AUTH
  AUTH -->|signed webhooks| INT[Integrations]
```

## 3. Actors and administrative roles

Role names follow BRS §3. Control-plane capability groups are defined in code as a fixed catalogue; built-in roles are immutable; custom roles compose catalogue permissions; no one may grant a permission they do not hold (grant ceiling).

| Capability group | Platform Owner | Platform Admin | Organization Owner | Organization Admin | Security Admin | App Admin | Unit Admin | Auditor |
|---|---|---|---|---|---|---|---|---|
| Platform settings, ceilings, feature flags | ✔ | ✔ (no ceilings) | – | – | – | – | – | – |
| Platform administrators | ✔ | – | – | – | – | – | – | – |
| Organization lifecycle (create, suspend, delete) | ✔ | ✔ | – | – | – | – | – | – |
| Organization settings and policies | – | read | ✔ | ✔ | policies | – | – | read |
| Users and credentials (organization) | – (break-glass only) | – (break-glass only) | ✔ | ✔ | suspend / MFA reset | – | unit members | read |
| Units and groups | – | – | ✔ | ✔ | – | – | own unit | read |
| Applications, scopes, resources | – | – | ✔ | ✔ | – | ✔ | – | read |
| Roles, permissions, policies | – | – | ✔ | ✔ | ✔ | app roles | – | read |
| Keys (rotate, revoke) | platform keys | platform keys | – | – | organization keys | – | – | read metadata |
| Identity providers (federation) | – | – | ✔ | ✔ | ✔ | – | – | read |
| Sessions (view/revoke) | – | – | ✔ | ✔ | ✔ | – | unit members | read |
| Devices (approve, revoke) and device lock policy | – | – | ✔ | ✔ | ✔ | – | unit members (no policy) | read |
| Audit and security events | all | all | organization | organization | organization | – | – | organization (read-only) |
| Break-glass approval | ✔ (two approvers required) | ✔ | – | – | – | – | – | – |

End users manage only their own account; applications and services act through OAuth client identities; external IdPs are trusted only through configured federation.

## 4. Constraints and assumptions

- **Stack (BRS §16):** .NET 10 LTS, ASP.NET Core, EF Core + Dapper, PostgreSQL, Valkey, OpenBao, React + TypeScript, OpenIddict; modular monolith; Docker Compose deployment.
- **Licensing:** zero licence cost for the core; every dependency passes the gate in `docs/compliance/license-policy.md`.
- **Hostname-based organization resolution:** requires wildcard DNS and a wildcard (or per-host) TLS certificate for organization hosts.
- **Assumptions:** time is synchronised (NTP); SMTP is available for production; browsers are current evergreen; operators control the proxy and trusted-proxy configuration.

## 5. System-level requirements

Each line names the owning spec(s); requirement text is in the spec.

| Area | Requirement summary | Owning spec(s) |
|---|---|---|
| Tenancy | Hostname → organization before authentication; no fallback; layered isolation (L1–L6) | 001 |
| Authentication | Password + TOTP + recovery codes; external OIDC; SSO and logout; step-up | 004, 009, 010, 014 |
| Protocol | Authorization Code + PKCE, client credentials, refresh rotation, introspection, revocation, discovery, JWKS | 007 |
| Applications | Registration by type, credentials with rotation, exact redirect URIs, scopes and resources | 008, 012 |
| Authorization | RBAC, versioned ABAC, control-plane catalogue, evaluation API | 013 |
| Keys | Per-organization keys, rotation with overlap, emergency revocation, recovery | 006 |
| Sessions | Server-side sessions, limits, revocation, device trust via server credentials, administrator-enabled device lock | 011 |
| Audit | Atomic, append-only, hash-chained, searchable, retained per policy | 015 |
| Notifications | SMTP delivery with retry, localisation, history | 003 |
| API | REST + OpenAPI, versioning, idempotency, rate limiting, webhooks | 016 |
| UI | Server-rendered auth pages; Console and Account Portal behind a BFF | 009, 017, 018 |
| Operations | Health, backup/restore, DR, observability, runbooks | 021 |

## 6. External interfaces

| Interface | Direction | Protocol | Notes |
|---|---|---|---|
| OIDC provider endpoints | inbound | HTTPS, OAuth 2.0 / OIDC | per organization host |
| Management API | inbound | HTTPS REST, OpenAPI 3.1, bearer tokens | `/admin/v1`, `/account/v1`, `/authz/v1` |
| Federation | outbound | OIDC discovery, token, JWKS | SSRF-safe fetcher |
| Webhooks | outbound | HTTPS, HMAC-SHA256 signed | retry + dead-letter |
| SMTP | outbound | SMTP over TLS | MailKit |
| PostgreSQL | internal | Npgsql | RLS, per-module schemas |
| Valkey | internal | RESP | counters, caches, pub/sub |
| OpenBao | internal | HTTPS API | Transit/KV per ADR-006 |
| Observability | outbound | OTLP, Prometheus scrape | OTel collector |

## 7. Quality attributes

Targets and verification methods: [`nfr-catalogue.md`](nfr-catalogue.md). Security baseline: [`../architecture/security-baseline.md`](../architecture/security-baseline.md). Threats: [`../architecture/threat-model.md`](../architecture/threat-model.md).

## 8. Data requirements

Logical model and conventions: [`../architecture/data-architecture.md`](../architecture/data-architecture.md). Retention classes (BRS §9.3) and erasure precedence: ADR-018. Every tenant-owned row carries `organization_id`; exports and jobs carry organization context.

## 9. Acceptance and release

BRS §13 acceptance criteria map to scenarios in `traceability.csv`; release-specific gates are listed in [`release-roadmap.md`](release-roadmap.md); approval criteria are BRS §18 plus the Definition of Done ([`../quality/definition-of-done.md`](../quality/definition-of-done.md)).
