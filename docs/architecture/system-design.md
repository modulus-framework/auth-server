# Synvro Identity: System Design and Development Roadmap

> Status: consolidated view of the spec pack as of 2026-11-20. This document **summarises** the spec pack; it introduces no new requirements. Where it disagrees with the sources, the sources win (precedence: Constitution > ADRs > `docs/architecture/*` > module `plan.md` > `tasks.md`).
> Values marked *(proposed)* are defaults awaiting owner confirmation (`docs/requirements/open-questions.md`).
> Open items are marked **[NEEDS CLARIFICATION]** and collected in section 16.

---

## 1. Purpose and status

Synvro Identity is a self-hosted, multi-organization IAM platform: .NET 10 / ASP.NET Core, OpenIddict, PostgreSQL, Valkey, OpenBao, React + TypeScript.

- The repo is in the **specification phase**. No source code exists. The first implementation milestone is **M0** (spikes S1–S4 + module 000).
- Of the 20 ADRs, **ADR-001**, **ADR-014** and **ADR-015** (MIT) are Accepted. ADR-017 is Deferred. **ADR-003, 006 and 007 are blocked on spikes S1, S2 and S4.** The rest are Proposed.
- Module specs 000–021 are **Accepted and implementation-ready** (2026-11-20; see `docs/requirements/implementation-readiness.md`); 001, 006, 007, 009 and the SPA specs are conditional on spikes S3, S2, S1 and S4.
- Dependency versions are not locked and nothing in `docs/compliance/dependency-inventory.md` is "Verified" yet (an M0 task). OpenAPI contracts, column-level data models and the permission catalogue now exist for every R1 module.

---

## 2. What to develop

### 2.1 Scope by release

| Release | Modules | Notes |
|---|---|---|
| **R1 (MVP)** | 000 foundation, 001 organization-tenancy, 002 platform-bootstrap, 003 notifications (email only), 004 users-credentials, 005 units-groups, 006 key-lifecycle, 007 oidc-protocol, 008 applications-scopes, 009 authentication-flows, 010 mfa-totp, 011 sessions-devices, 012 consent, 013 authorization (RBAC + basic ABAC), 014 oidc-federation, 015 audit-security-events, 016 management-api, 017 identity-console, 018 account-portal, 020 reporting (core counters, CSV/JSON), 021 operations | All P0 + TOTP, OIDC federation, basic ABAC, key lifecycle, sessions, audit |
| **R1.1** | 019 branding-templates, 020 PDF exports, device flow (007), email OTP (010), SMS *interface only* | Remaining P1 items |
| **R2** | 100 passkeys and security keys, 101 SCIM, 102 advanced ABAC (OPA seam), 103 advanced security monitoring, 104 phone (SMS/voice) OTP, 106 authentication policy and assurance | Needs the authenticator contract (`IAuthenticator`, FR-MFA-008, frozen in R1, owned by 010) and stable R1 security-event schema. Token Exchange is "R2+ pending S1" |
| **R3** | 200 SAML, 201 advanced federation, 202 risk-based auth, 105 mobile push (protocol plus iOS/Android SDKs, no store app) | 200 starts with spike S5 / ADR-017 (library and licence) |

Specs 100–106 and 200–202 are outlines only (80–150 words each).

### 2.2 Out of scope (BRS §15)

HR system, ERP user-admin replacement, external SIEM, managed cloud service, hardware HSM, mandatory Kubernetes, mandatory commercial IAM.

### 2.3 Release gates

AC-013 (passkeys) and AC-021 (SCIM) are R2 gates. AC-022 (SAML) is an R3 gate. None blocks the first production release.

---

## 3. Recommended build order

The roadmap defines M0–M9 (`docs/requirements/release-roadmap.md`). The adjustments below come from the dependency review in section 16 and are **recommendations** for the owner to confirm. Sizes are the roadmap's *(proposed)* estimates for one developer with AI agents.

| M | Build | Exit gate | Size |
|---|---|---|---|
| **M0** | Spikes **S1–S4**; module **000** (22 tasks); API conventions from 016 (OpenAPI, pagination, idempotency); Compose and observability baseline from 021 | ADR-003/006/007 accepted; CI green with licence, vuln, secret and arch gates; `docker compose up` works; AC-025 continuous from here | L |
| **M1** | **001** (needs S3 result), **002**. Pull forward thin slices: audit append and hash-chain write path (015 AUD-001/002), control-plane authz (013 AZ-002, built-in roles, grant ceiling), minimal 004 for platform-admin identities. Wire the `Isolation.Tests` fixture | AC-001/002/003 | L |
| **M2** | **003**, **004**, finish **015** (search, export, retention, redaction corpus) | AC-010/011/020; redaction corpus green | XL |
| **M3** | **006**, **008**, **007**, basic **009** login page. 007 uses Contracts-only stubs for 011 and 012 | AC-004–009/018/019; OIDF Basic OP conformance; rotation under load | XL |
| **M4** | **010**, **011** (including **device lock**, FR-SES-005..012), **012**, full **009** (federation buttons stubbed via Contracts) | AC-012/016; session/cookie security tests; AS-SES-08..17 | L, growing (re-estimate after M3) |
| **M5** | finish **013** (ABAC lifecycle, decision log, evaluate API), **005** | AC-014/015 | L |
| **M6** | **014** (Google, Entra ID, generic OIDC, second Synvro) | AC-017 | M |
| **M7** | finish **016** (webhooks, reports), **017**, **018**, **020** core | E2E flows; a11y audit; every admin API has a Console path | XL |
| **M8** | **021** (restore drills, runbooks, 3-instance run), security acceptance, load tests, isolation pen-test | AC-023/024/025; all BRS §18 criteria. **R1 candidate** | L |
| **M9** | R1.1: **019**, device flow, email OTP, PDF reports, SMS interface | Per-feature gates | M |

**Critical path:** M0 spikes → M1 → M3. The Console (M7) can start progressively as soon as the first admin API lands (contract-first).

**Per-module workflow:** Specify → Clarify → Plan → Tasks → Implement (tests first, one task at a time, build green after each).

---

## 4. System context and containers

### 4.1 Actors

- **Administrative roles (8):** Platform Owner, Platform Admin, Organization Owner, Organization Admin, Security Admin, App Admin, Unit Admin, Auditor.
- **Others:** End User; Application/Service (machine identity via an OAuth client); External IdP (trusted only through configured federation); Integrations (signed webhooks); Resource servers (JWKS, introspection, `authz.evaluate`).
- Platform roles have **no** access to organization end-user data except through audited, time-boxed, dual-approved **break-glass** (BRS-v1.1 A-10).

### 4.2 Context

```mermaid
flowchart LR
  EU[End user] -->|browser| SYN
  ADM[Admins] -->|Console via BFF| SYN
  APP[Client apps] -->|OIDC / OAuth2| SYN
  RS[Resource servers] -->|JWKS, introspect, authz.evaluate| SYN
  SYN[Synvro Identity] -->|OIDC RP| EXT[External IdPs: Google, Entra, other Synvro]
  SYN -->|SMTP| MAIL[Mail server]
  SYN -->|signed webhooks| INT[Integrations]
```

### 4.3 Containers

```mermaid
flowchart TB
  PX[Reverse proxy HAProxy/Nginx, TLS] --> WEB[Host.Web x N stateless]
  WEB --> PG[(PostgreSQL)]
  WEB --> VK[(Valkey)]
  WEB --> OB[(OpenBao)]
  WRK[Host.Worker leader-elected jobs] --> PG
  WRK --> VK
  WRK --> OB
  WRK --> SMTP[SMTP]
  WEB --> OTEL[OTel collector] --> PROM[Prometheus] --> GRAF[Grafana optional]
```

- **Host.Web** serves auth endpoints, admin API, account API, the BFF and the static SPAs. **Host.Worker** runs the outbox dispatcher, key rotation, retention, rollups, reconcile and notifications.
- Web instances hold no in-process shared state (NFR-SCAL-002; AC-024 proves 3 instances).
- Platform organization host is `auth.<domain>`; customer organizations are `<slug>.auth.<domain>`.

---

## 5. Logical architecture

**Modular monolith** (ADR-001, Accepted). One deployable, enforced boundaries.

```
src/Host/Synvro.Host.Web | Synvro.Host.Worker
src/BuildingBlocks/{Domain, Application, Infrastructure, Organizations, Observability}
src/Modules/<M>/Synvro.Modules.<M>.{Contracts, Domain, Application, Infrastructure, Api}
tests/{Architecture.Tests, Isolation.Tests, Conformance.Tests, Load.Tests, <M>.UnitTests, <M>.IntegrationTests}
web/{console, account, shared}      deploy/{compose, proxy, otel, prometheus, grafana, openbao}
```

**Rules (enforced by `Architecture.Tests`, build fails on violation):**
- A module references only another module's `Contracts`.
- `Domain` references only `BuildingBlocks.Domain`. `Application` never references `Infrastructure`.
- OpenIddict packages only in `Synvro.Modules.Protocol.Infrastructure` (module 007).
- One PostgreSQL schema per module, own migration history, no cross-schema FKs. Cross-module reads go through Contracts or a read model.
- Cross-module side effects use integration events via the transactional outbox, never in-transaction calls.
- Pipeline behaviours (validation, authorization, organization-context, unit-of-work, audit, idempotency) live in `BuildingBlocks.Application`.

### 5.1 Module dependencies (Contracts only, as declared)

| Module | Depends on | Module | Depends on |
|---|---|---|---|
| 000 | none | 011 | 004 |
| 001 | none | 012 | 004, 008 |
| 002 | 001, 004, 013 | 013 | 001, 004, 005 |
| 003 | 001 | 014 | 004, 009 |
| 004 | 001, 003 | 015 | 001 (consumes events from all) |
| 005 | 004 | 016 | 001, 013, 015 |
| 006 | 001 (event contracts only) | 017 | 016 |
| 007 | 001, 004, 006, 008, 011, 012, 013 | 018 | 016, 004, 010, 011, 012, 014 |
| 008 | 001 | 019 | 001, 003 |
| 009 | 004, 007, 010, 011, 013 | 020 | 015 |
| 010 | 004, 003 | 021 | none |

The table is a **DAG** (verified from the `Depends on` lines of every spec). 007 also depends on 013 for role/group claims (`IClaimsResolver`); 013 does not depend on 007. The cycles in the earlier draft were removed as follows (details in `modules-and-boundaries.md` §3):
- **001 ↔ 006/013:** 001 owns the `organization.provisioning_step_completed` event (`step` = `keys` | `rbac-defaults`); 006 and 013 publish it; 001 references neither.
- **004/005 ↔ 013:** authorization enforcement is a pipeline behaviour in `BuildingBlocks.Application` (`IPermissionAuthorizer`); 013 implements it and consumes 004/005, which no longer depend on 013.
- **007 ↔ 011:** 007 depends on 011 (`ISessionReader`, `ISessionClientRegistrar`); 011 publishes `session.revoked` and does not reference 007.
- **009 ↔ 014:** 014 is an authentication-method extension that depends on 009; 009 exposes `IExternalLoginProvider` and `ILoginCompletion`.

---

## 6. Tenancy and organization isolation

**Model (ADR-002, Proposed, validated by S3):** shared database, shared tables, `organization_id` column on every organization-owned row. Database-per-organization and schema-per-organization were rejected.

### 6.1 Organization resolution (first middleware, before auth and CORS)

1. Take `Host`. Honour `X-Forwarded-Host` only if the peer is in `TrustedProxies`.
2. Normalise: lowercase, strip port, IDNA/punycode, reject non-LDH.
3. Look up `organization_domains(hostname)`: in-memory cache → Valkey → PostgreSQL. Negative results are cached briefly.
4. Unknown host → **421 Misdirected Request**. There is no fallback organization.
5. Organization not `Active` → 403 organization-unavailable. Auth endpoints refuse.
6. Populate the scoped `IOrganizationContext { OrganizationId, Slug, Issuer, Settings(version) }`.
7. Organization-scoped admin routes are `/admin/v1/organizations/{organizationId}/…`, authorised against the path organization. **`organization_id` is never taken from a request body.**

### 6.2 Isolation layers (all fail closed)

| Layer | Mechanism |
|---|---|
| L1 | Pipeline behaviour throws if `IOrganizationContext` is absent |
| L2 | EF global filter on every `IOrganizationOwned` entity. `IgnoreQueryFilters` forbidden outside an allow-listed `PlatformScope` (arch test) |
| L3 | Dapper reads via an `IOrganizationQuery` helper that injects `organization_id = @organizationId`; raw-SQL analyzer |
| L4 | PostgreSQL RLS: `USING (organization_id = current_setting('app.organization_id')::uuid)`. App role is not table owner and has no `BYPASSRLS`. `SET LOCAL app.organization_id` per transaction. Missing setting → zero rows |
| L5 | Valkey keys `r:{organizationId}:…`; OpenBao paths `organizations/{organizationId}/…` with per-organization policies |
| L6 | `Isolation.Tests`: replay every organization-scoped endpoint with organization B credentials against organization A resources. Expect 404 (preferred) or 403, no side effects. A route registry derived from OpenAPI fails CI if a route is missing |

Foreign-organization IDs return **404, not 403**. Jobs carry `organization_id` and establish context explicitly. A job without it is rejected. Platform-wide jobs run in `PlatformScope` and iterate organizations.

### 6.3 Organization lifecycle (state names verbatim)

`Provisioning → Active ⇄ Suspended → Archived → PendingDeletion → Deleted`

- Leaving `Provisioning` requires a unique hostname, issuer, initial signing and encryption keys, default policies and roles (idempotent saga with compensation).
- `PendingDeletion` grace 30 days *(proposed)*; slug reserved 365 days *(proposed)*; keys destroyed last; tombstone `{organization_id, slug, deleted_at}`.
- The **Platform Organization** is a real organization, not a code special case. The Console is a confidential OIDC client of it.

---

## 7. Data architecture

- **Conventions:** UUIDv7 ids, `timestamptz` UTC, snake_case, `row_version` for optimistic concurrency, soft delete only for users, forward-only expand/contract migrations, one migration history per module.
- **Schemas:** `organizations`, `platform`, `api`, `users`, `units`, `authn`, `mfa`, `authz`, `apps`, `protocol`, `keys`, `sessions`, `consent`, `federation`, `audit`, `notify`, `branding`, `reporting`, plus the shared `core` (outbox) and `quartz` schemas owned by module 000. `platform` tables are not RLS. Each schema has exactly one owning module.
- **DB roles:** separate migration role, application role (no table ownership, `INSERT, SELECT` only on `audit_events`), and a retention role for partition drops.
- **Notable tables**

| Module | Tables |
|---|---|
| 001 | `organizations`, `organization_domains`, `reserved_slugs`, `organization_tombstones` |
| 002 / 016 | `platform_settings`, `platform_admins`, `feature_flags`, webhooks, idempotency |
| 003 | `templates`, `deliveries`, `outbox_messages` (shared building block) |
| 004 | `users`, `user_emails` (unique `(organization_id, email_normalized)` where verified), `user_phones`, `user_profiles`, `password_credentials`, `password_history` |
| 005 | `units`, `unit_members`, `groups`, `group_members` |
| 006 | `key_versions` (`kid` unique, `public_jwk`, `vault_ref`, lifecycle timestamps), `key_events` |
| 007 | OpenIddict custom entity types carrying `organization_id`; mapping `apps.applications ↔ protocol.applications` |
| 008 | `applications` (unique `(organization_id, client_id)`), `application_credentials`, `redirect_uris`, `post_logout_uris`, `allowed_origins`, `scopes`, `scope_claims`, `resources`, `resource_scopes` |
| 009 / 010 | `login_attempts`, `login_challenges`, `authenticators`, `recovery_codes` |
| 011 / 012 | `sessions`, `session_clients`, `device_registrations`, `user_consents` |
| 013 | `roles`, `permissions`, `role_permissions`, `role_assignments`, `policies`, `policy_versions`, partitioned `decision_log` |
| 014 | `identity_providers`, `external_accounts` (unique `(idp_id, subject)`), `mappers` |
| 015 | `audit_events` (monthly partitions, nullable `organization_id`, `prev_hash`, `hash`), `security_events` |

Column-level definitions do not exist yet. Each `data-model.md` ends with a "to complete at planning time" checklist.

---

## 8. Protocol and tokens (modules 007, 008)

**Engine:** OpenIddict, **custom event handlers + organization-carrying EF stores** that resolve issuer and credentials from `IOrganizationContext` (ADR-003 option a). Fallback if S1 fails: shell-per-organization service container (option b). A custom protocol layer is rejected.

### 8.1 Endpoints and grants

`/.well-known/openid-configuration`, `/connect/{authorize, token, userinfo, logout, revocation, introspect}`, `/connect/jwks`; device flow (`/connect/device`, `/connect/verification`) in R1.1.
Grants: `authorization_code` + PKCE (S256 only), `client_credentials`, `refresh_token`, `device_code` (R1.1). Implicit and ROPC are blocked. Redirect URIs are exact-match (loopback ports allowed for native apps). No wildcards anywhere.
`iss` = `https://<organization-host>/`, unique per organization. RFC 9207 `iss` response parameter. One `aud` per resource via RFC 8707. PAR, mTLS and RFC 8693 token exchange are decided by the S1 feature matrix.

### 8.2 Token defaults *(proposed)*

| Item | Default | Ceiling |
|---|---|---|
| Access token | JWT ES256, 10 min | 60 min |
| ID token | 10 min | 60 min |
| Refresh token | 14 d sliding, 90 d absolute, rotation + reuse detection | 1 y absolute |
| Auth code | 60 s, single use | 5 min |
| Device code | 10 min, 5 s poll | 15 min |
| Algorithms | ES256 default, RS256 compat, EdDSA opt-in | never `none`/HS* for asymmetric clients |

### 8.3 Revocation (ADR-005)

Short-lived JWT + rotating refresh with reuse detection + Valkey deny-list keyed by session id and `kid`. Resources flagged sensitive receive **reference tokens** and introspect. Staleness for JWT resources is at most the access-token lifetime.

```mermaid
sequenceDiagram
  participant C as Client app
  participant R as Organization host (Host.Web)
  participant K as Keys (006)
  participant S as Sessions (011)
  C->>R: GET /connect/authorize (PKCE)
  R->>S: session / login (009)
  R-->>C: code
  C->>R: POST /connect/token (code + verifier)
  R->>K: sign (kid, organization key)
  R-->>C: access, id, refresh
  C->>R: refresh
  R-->>C: rotated refresh (reuse => family revoked, security event)
```

Applications are synced into the protocol store transactionally, with a reconciliation job (FR-APP-007). A `Synvro.ResourceServer` helper package validates tokens (FR-OID-009) and, for operations the API calls sensitive, asks introspection with the resource's linked client (FR-OID-010; built 2026-12-08, `src/ResourceServer`); access tokens carry `aud` from the resources owning their scopes.

---

## 9. Keys and secrets (module 006, ADR-006 pending S2)

- **OpenBao** per-organization paths and policies. Lean: **Transit** (non-exportable) for data-encryption keys; signing also via Transit if p95 allows at 200 tokens/s, otherwise KV with in-memory keys and a short-TTL cache.
- **Key state machine (verbatim):** `Generated → Active → Retiring → Retired → Destroyed`; `Revoked` reachable from `Generated|Active|Retiring`.
  - Exactly one `Active` key per `(organization, purpose, algorithm)`.
  - `Retiring` keys stay in JWKS for max token lifetime + clock skew. `Revoked` keys leave JWKS immediately and are rejected through the `kid` deny-list.
  - Rotation defaults *(proposed)*: 90 days, 24 h activation overlap.
- **Outage:** OpenBao down or sealed stops issuance at once (503); validation and JWKS are unaffected. Never weaker crypto (Constitution XI).
- **Data Protection key ring** stored in PostgreSQL, encrypted with a Transit key (FR-KEY-006).
- **Recovery:** raft snapshot + Shamir unseal (e.g. 3-of-5, separate custodians). Verified quarterly (NFR-DR-003).
- **Other secrets:** client secrets are peppered HMAC-SHA-256, shown once. Passwords are Argon2id (tuned for ≈100 ms, floor m=19 MiB, t=2, p=1) behind a custom `IPasswordHasher` that verifies imported PBKDF2/bcrypt/Argon2 hashes and rehashes on login (ADR-004). TOTP secrets are AES-256-GCM with an organization data key. Recovery codes: 10, 80-bit, stored hashed. Federation secrets live in OpenBao KV by reference.

---

## 10. Authentication, sessions, consent, federation

- **Auth pages are server-rendered** (ADR-007 option b, pending S4): nonce CSP, CSS-variable theming only, no tenant JavaScript. The **Console and Account Portal** are React SPAs behind a **BFF** that performs the OIDC code flow, keeps tokens out of the browser and proxies API calls with antiforgery and Origin checks. `__Host-` cookies.
- **Login pipeline (009):** ordered steps (primary → MFA → step-up) yielding `acr`/`amr`. Generic errors, uniform timing, progressive lockout (5 failures / 15 min, 15 min lock doubling to 24 h). SSO with `prompt`, `max_age`, `login_hint`, `acr_values`. RP-initiated and Back-Channel Logout 1.0.
- **Authentication methods (ADR-020, A-16):** one `IAuthenticator` contract owned by 010 with a capability descriptor (factor type, roles, `phishing_resistant`, `device_bound`, `user_verification`, `restricted`, `amr`); 009 and policy work on capabilities, never method names. Today TOTP and recovery codes (R1), email OTP (R1.1); R2 adds passkeys and security keys (100), SMS/voice OTP (104, `restricted`) and assurance-class policy (106); R3 adds mobile push with number matching (105). No silent downgrade: fallback and recovery are never weaker than the strongest enrolled factor.
- **MFA (010):** TOTP RFC 6238 (±1 window, replay protection), 10 recovery codes, enforcement by organization/app/group, admin reset (step-up), trusted browser ≤ 30 d *(proposed)*, `IAuthenticator` extension seam for passkeys and email OTP.
- **Sessions (011):** server-side in PostgreSQL with a Valkey cache. Idle and absolute lifetimes, concurrency `block|evict-oldest`, listing and revocation, unusual-session flag (offline GeoIP only).
  - Session states: `Active → Idle-Expired | Expired | Revoked`. A revoked session never returns to `Active`.
  - Refresh-token family: `Active → Rotated → Revoked`. Reuse emits `security.refresh_reuse_detected`.
- **Device lock (011, 009, 007; ADR-019, BRS-v1.1 A-15):** an administrator sets a policy `off | monitor | enforce` per organization, tightenable per unit, group, application and user. Under `enforce` no session, SSO continuation, code or token is issued unless the request carries a signature, over a single-use server challenge, from an `Approved` device of that user (browser: WebCrypto ECDSA P-256 key with `extractable:false`; native keys in R2 with attestation). The gate runs after credentials and MFA, so it reveals nothing about accounts, and fails closed. Sessions and refresh families are bound to `device_id` and re-checked on every refresh, introspection and userinfo; suspend or revoke kills them at once.
  - **Device registration states (verbatim):** `Pending → Approved ⇄ Suspended → Revoked`; `Pending → Rejected | Expired`.
  - **Enrollment:** only after full authentication, creating `Pending` and no session. Approval is by an administrator with `device.approve`, an already `Approved` device, or a single-use hashed enrollment code. A device cannot approve itself. Defaults *(proposed)*: 3 devices per user, pending 72 h, code 24 h.
  - **Safety:** `monitor` mode reports would-be denials; a self-lockout guard blocks `enforce` if the acting admin has no approved device; an organization owner or security admin can drop to `monitor`/`off` with step-up.
  - **Limits stated openly:** malware on the enrolled device can use its key, and an issued access token lives until expiry unless the resource uses reference tokens. DPoP and hardware attestation are R2.
- **Consent (012):** modes `implicit`, `required`, `explicit-every-time`; incremental consent; revoking consent revokes dependent refresh tokens.
- **Federation (014):** Synvro as OIDC RP. Code + PKCE, `state`, `nonce`, issuer and `aud` validation. First-login policy `link-existing-after-verified-email | create | deny`. Provider claims never override protected local attributes. Outbound calls use an SSRF-safe, DNS-rebinding-safe fetcher with an egress allow-list.
- **User lifecycle (004), verbatim:** `Pending → Active ⇄ Inactive`; `Active ⇄ Locked`; `Active ⇄ Suspended`; `* → Archived`; `* → Deleted` (anonymise PII). Only `Active` may authenticate.
- **Application credential:** `Active → Expiring(grace) → Expired | Revoked`, at most two valid secrets, 24 h overlap *(proposed)*.

---

## 11. Authorization (module 013, ADR-008)

- **RBAC:** permission `<resource>.<action>`; roles scoped to organization, unit or application; acyclic inheritance, max depth 5 *(proposed)*; assignments to users or groups.
- **Control-plane catalogue** is fixed in code. **Built-in roles (immutable):** `platform-owner`, `platform-admin`, `organization-owner`, `organization-admin`, `security-admin`, `app-admin`, `unit-admin`, `auditor`. Custom roles compose catalogue permissions. **Grant ceiling:** nobody can grant a permission they do not hold (AB-14).
- **ABAC:** a typed JSON condition tree evaluated by a pure engine behind `IPolicyEngine` (so OPA can be added in R2). R1 operators: `eq ne in contains gt gte lt lte within all any not exists`. Depth, size and time budgets enforced. No scripting.
- **Decision order:** organization guard (outside policy, non-overridable) → RBAC → ABAC. Deny by default; explicit deny beats allow.
- **API:** `POST /authz/v1/decisions:evaluate` → `{decision, reasons[], policyVersions[], decisionId}`. Denies always logged, allows sampled.
- **Policy version lifecycle:** `Draft → Tested → Published → Superseded`. Rollback re-publishes an earlier version as a new version. Publish is atomic and invalidates caches via `policy_set_version`.
- **Administrator hardening:** MFA mandatory for all admin roles; step-up (`max_age=300`) for organization delete, key revoke, secret reveal, break-glass; admin sessions ≤ 8 h absolute.

---

## 12. Cross-cutting services

- **Audit (015, ADR-010):** every privileged command writes its audit event **in the same transaction**. Append-only, per-organization hash chain `SHA-256(prev_hash ‖ canonical_json(event))`, monthly partitions, daily off-host anchor, verify endpoint. It detects tampering but does not stop a superuser DBA. Deletion pseudonymises PII and keeps a tombstone (ADR-018). Legal hold overrides deletion.
- **Eventing (ADR-011):** transactional outbox + in-process dispatcher in the Worker + Quartz.NET schedules. No broker in R1. At-least-once delivery, so consumers are idempotent. DLQ runbook exists.
- **Notifications (003):** `INotificationChannel` (MailKit SMTP), per-organization override, outbox with exponential backoff (8 attempts), sandboxed localised templates (fallback `locale → organization default → en`), metadata-only history.
- **Rate limiting and cache (ADR-009):** Valkey. Security counters fail **closed** in strict mode (conservative per-instance fallback otherwise); read caches fail **open** to PostgreSQL; deny-lists fall back to introspection-time checks.

| Endpoint | Limit |
|---|---|
| `/connect/token` | 60/min/client |
| `/connect/authorize` | 120/min/IP |
| login | 10/min/IP |
| password reset | 5/h/account |
| OTP verify | 5/10 min/account |
| admin API | 600/min/principal |

- **API conventions (ADR-012, 016):** contract-first OpenAPI 3.1 diffed in CI; RFC 9457 problem details with stable `code`; cursor pagination; ETag/`row_version`; `Idempotency-Key` (24 h) on creating POSTs; `/v1` URL versioning; `POST resource:verb` actions; `X-Correlation-Id`. Management API uses OIDC bearer plus control-plane authorization, **no API keys**.
- **Webhooks:** HMAC-SHA256 signed with timestamp and replay window, retry and dead-letter (AB-17).
- **Reporting (020):** hourly counters (users, logins, MFA adoption, tokens, registrations); async reports CSV/JSON in R1, PDF in R1.1.

---

## 13. Security architecture

- **Standards:** ASVS 4.0.3 L2 platform-wide, **L3** for token, key and session modules (NFR-SEC-001); RFC 9700; OIDF mix-up / PKCE-downgrade checklist. Abuse cases AB-01–AB-22 each need a spec citation and an automated test (`docs/architecture/threat-model.md`).
- **Passwords (NIST 800-63B):** min 12, max ≥ 64, no composition rules, offline k-anonymity breached-password check, history N=5.
- **Cookies/CSRF:** `__Host-`, `Secure`, `HttpOnly`, `SameSite=Lax` (Strict for the admin BFF); antiforgery + `Origin`/`Sec-Fetch-Site` checks for cookie flows.
- **CSP (auth pages):** `default-src 'none'; script-src 'self' 'nonce-…'; frame-ancestors 'none'; base-uri 'none'; form-action 'self' <registered redirect origins>`. HSTS, `X-Content-Type-Options`, `Referrer-Policy: no-referrer`, deny-all `Permissions-Policy`.
- **Templates:** Liquid-style sandbox (Fluid or Scriban, chosen in S4), allow-listed variables and filters, HTML-encoded output. Uploads: PNG, sanitised SVG, WEBP from a separate asset origin.
- **Secrets hygiene:** never log, return or audit secrets, tokens, recovery codes or key material. Central `[Sensitive]` redaction, canary-corpus tests.
- **Supply chain:** licence allow-list (MIT, Apache-2.0, BSD-2/3, ISC, PostgreSQL, MPL-2.0 unmodified). GPL/AGPL only as separate unmodified services (HAProxy, Grafana, k6). SBOM per release, digest-pinned signed images.

---

## 14. Deployment and operations

| Topology | Shape |
|---|---|
| Dev | Compose: web, worker, PostgreSQL, Valkey, OpenBao (dev mode), Mailpit, OTel collector |
| Single VPS (R1 reference) | proxy, 2 web, worker, PostgreSQL, Valkey, OpenBao raft (Shamir-sealed), OTel, Prometheus |
| HA | proxy pair, ≥ 3 web, ≥ 1 worker (leader-elected), PostgreSQL primary + replica with WAL archiving, Valkey + replica, OpenBao raft ×3 |
| Dokploy | same Compose definition |

- **Proxy rules:** overwrite `X-Forwarded-*`; app trusts them only from `TrustedProxies` CIDRs; do not rewrite `Host`; `/metrics` on an internal listener; health at `/health/ready`. TLS 1.2+ (1.3 preferred), HSTS. Wildcard cert (DNS-01) or per-host certs; custom domains need a verified CNAME.
- **Sizing:** ≤ 50 req/s and 100k users: 2 web (2 vCPU / 2 GB), PostgreSQL 4 vCPU / 8 GB. ≤ 200 req/s and 1 M users: 3 web (4 vCPU / 4 GB), PostgreSQL 8 vCPU / 32 GB + replica, OpenBao raft ×3.
- **Configuration:** layered (defaults → appsettings → environment → OpenBao refs), fail-fast validation. First run uses a one-time setup token delivered by a protected file (ADR-016), then setup mode is permanently disabled. No default credentials.
- **Upgrade:** backup → expand migrations → rolling restart → smoke tests → contract migrations next release. Rollback = redeploy previous image.
- **Observability (ADR-013):** Serilog JSON logs with mandatory `traceId`, `correlationId`, `organizationId|platform`, `module`, `event`, `outcome`; OpenTelemetry traces (100 % errors, 10 % success *(proposed)*); Prometheus metrics with top-N organization labels. SLOs *(proposed)*: auth availability 99.9 % / 30 d, token p95 < 150 ms, login p95 < 300 ms, notifications ≤ 60 s for 99 %. Critical alerts: KeyRevoked, OpenBaoUnavailable, AuditChainBreak.
- **DR:** RPO ≤ 5 min, RTO ≤ 1 h. PostgreSQL daily base + WAL (30 d); OpenBao hourly raft snapshots (14 d, off-host); unseal keys stored apart. Restore order: pinned release → OpenBao restore and unseal → PostgreSQL PITR → start web/worker → verify (`kid`s unchanged, owner sign-in, token issue, audit chain) → warm Valkey. Drills: full restore and unseal quarterly; failover and Valkey loss semi-annual.
- **Failure behaviour:** PostgreSQL down → unavailable. OpenBao sealed → issuance 503 immediately, validation continues. Valkey down → degraded per ADR-009. SMTP down → queue, retry, DLQ alert.
- **Runbooks** (`docs/operations/runbooks/`): device-lock-rollout-and-recovery, dlq-drain, key-compromise, mass-lockout, openbao-sealed, postgres-failover, organization-restore, upgrade-rollback, valkey-outage.

---

## 15. Quality and delivery

- **Targets *(proposed)*:** authorize/login p95 < 300 ms at 100 req/s; token p95 < 150 ms at 200 req/s; JWT validation p95 < 5 ms; admin lists on 1 M users p95 < 500 ms; organization resolution < 1 ms on cache hit. Reference capacity: 100 organizations, 1 M users, 200 auth req/s, 1,000 validations/s. WCAG 2.2 AA on auth and account portals. ≥ 80 % line coverage on Domain/Application.
- **Test layers:** unit, architecture, integration (Testcontainers with real PostgreSQL, Valkey, OpenBao, mail catcher; no in-memory substitute for RLS or migrations), contract, **isolation** and **redaction** (PR gates), OIDF conformance (Basic OP, Config OP) nightly, Playwright + axe E2E, k6/NBomber load, fault injection, CodeQL, OSV/Trivy, gitleaks, ZAP.
- **CI merge gates:** build, unit, arch, integration, contract, isolation, redaction, licence, vuln scan, secret scan, OpenAPI diff, spec-completeness script.
- **Rules:** every `AS-` scenario is an automated test tagged `FR` and `AS`. Test tasks precede implementation. Time is injected through `IClock`, no sleeps.
- **Definition of Done:** task (failing test first, no new analyzer warnings, expand/contract migrations, OpenAPI updated, audit and metrics on privileged ops), module (every FR automated, isolation suite covers all organization-scoped endpoints, quickstart runs on clean Compose), release R1 (all BRS §18 criteria, load report, signed ASVS L2 checklist, independent isolation verification, recorded restore and key-recovery drills, SBOM, signed images, docs).
- **Dependency gate:** a dependency may be added only after an entry exists in `docs/compliance/dependency-inventory.md` and its licence is on the allow-list.

---

## 16. Risks, spec defects and open decisions

### 16.1 Owner decisions (`docs/requirements/open-questions.md`)

- **D1** Synvro's own licence: **decided, MIT** (ADR-015 Accepted). Still to do: add a `LICENSE` file with the copyright holder and year, a third-party notices file in releases, and decide a contributor agreement or DCO.
- **D2** NFR targets: **decided** (PERF-001 revised to 25 logins/s, PERF-006/007 added, Argon2id ≈100 ms); AVAIL-002 reworded after S2 (OpenBao down stops issuance at once).
- **D3** R1 scope (F-01): **decided**: everything specified for R1 stays in R1, no cut line; schedule re-validated at M0 exit (roadmap §1.1).
- **D4** Break-glass: **decided** (two distinct non-requester approvers, one a platform owner; 4 h; organization-owner revoke).
- **D5** Dev hostnames: **decided**, `*.auth.localhost` (deployment.md).

### 16.2 Blocking clarifications and spikes

Spikes (all "Not started"):

| Spike | Days | Blocks | Decides |
|---|---|---|---|
| S1 | 5 | ADR-003; 001, 006, 007, 008 | One OpenIddict instance for many organizations? Feature matrix: device flow, PAR, mTLS, token exchange, back-channel logout, introspection, `private_key_jwt`; p95 at 200 req/s |
| S2 | 4 | ADR-006; 006, 007 signing path | Transit vs KV signing; rotation, outage, `kid` deny-list propagation, Shamir recovery |
| S3 | 3 | ADR-002; 001 and every data module | `SET LOCAL` under Npgsql/PgBouncer, no leaks across 10,000 concurrent requests, non-owner role, RLS at 1 M users, `PlatformScope` |
| S4 | 3 | ADR-007; 009, 017, 018 | Server-rendered auth pages vs SPA, BFF, i18n/RTL, template sandbox |
| S5 | 5 | ADR-017; 200 | SAML library (deferred until R2 completes) |

Open `[NEEDS CLARIFICATION]` items (30 markers over 17 specs; `check-spec-completeness.ps1 -Strict` fails while any remain). The R1 ones:

- 001: S3 result; slug reservation 365 d and PendingDeletion grace 30 d.
- 002: break-glass needs two distinct approvers (AB-21).
- 003: verify Mailpit and MailKit licences.
- 004: breached-password list source, cadence and licence; account deletion grace 14 d.
- 006: S2 result; dual-approval mechanics for platform key revocation.
- 007: S1 result and which of PAR, mTLS, device flow, token exchange are supported.
- 009: S4 result.
- 011: offline GeoIP database and licence.
- 016: PDF library (QuestPDF excluded as not OSI-licensed).
- 017: UI component set and data-grid accessibility.
- R2/R3 outlines carry their own (100, 101, 102, 103, 200, 201, 202).

### 16.3 Spec defects found during this review (fix before accepting plans)

1. ~~**Dependency cycles**~~ **Fixed** (see 5.1 and `modules-and-boundaries.md` §3). Resolution choices to confirm with the owner: authz as a pipeline abstraction, 014 as an extension of 009, 007 depending on 011.
2. ~~**Schema list mismatch**~~ **Fixed.** `modules-and-boundaries.md`, `data-architecture.md` and `spec-pack-plan.md` now list the same 17 schemas.
3. ~~**Schema ownership**~~ **Fixed**, so each schema has exactly one owning module: 019 now owns `branding` (template text stays in 003, edited through `ITemplateStore`); 020 owns `reporting` and reads audit data through 015 Contracts; 010 owns `mfa` (009 keeps `authn`); 016 owns `api` (feature flags stay in 002 `platform`). Owner to confirm.
4. ~~**Copied data models**~~ **Fixed** for 009, 010, 016, 019 and 020 (logical tables derived from the FRs; columns still to be completed at planning time). 017, 018 and 021 own no schema, so their placeholder checklists were removed. No column-level definitions exist anywhere yet.
5. ~~**017/018/021 tasks**~~ **Fixed:** T001/T002 now scaffold `web/console`, `web/account` and `deploy/` instead of .NET module projects.
6. ~~**Missing artefacts**~~ **Fixed:** every module with an HTTP API has an `openapi.yaml`; task files are regenerated against the accepted specs. `research.md` still exists only for 001, 006, 007, 009 (the spike modules).
7. ~~**Overview module count**~~ **Fixed** (21 R1 modules; 019 and PDF reports are R1.1).
8. ~~**Single VPS web count**~~ **Fixed** (`overview.md` now says 2, matching `deployment.md`).

### 16.4 Design gaps to decide

- ~~**Valkey-outage staleness**~~ **Decided (proposed, ADR-005/009 updates):** PostgreSQL is the source of truth for revocation state; Valkey only accelerates. Every authorization-server endpoint falls back to PostgreSQL when Valkey is down and fails closed if PostgreSQL is down. Only local JWT validation in resource servers is bounded by the access-token lifetime, which is documented as accepted residual risk, with `RevocationCheck: None | Introspect | SessionFeed` in the resource-server helper.
- ~~**Client-secret verification without OpenBao**~~ **Decided (proposed, security-baseline.md):** HMAC-SHA-256 with a versioned pepper loaded from OpenBao into process memory at start-up. Running instances keep verifying during an OpenBao outage; new instances stay unready until the pepper loads (fail closed); two peppers are valid during rotation.
- **Per-organization Account Portal client:** the Account Portal BFF must be a confidential OIDC client of each organization, but no spec says who creates it. Proposed: an extra step in the organization provisioning saga (001, with 008), secret or key held in OpenBao. To be confirmed by spike S4 (see `docs/architecture/spikes/S4-plan.md`). **[NEEDS CLARIFICATION]**
- **Early-milestone slices:** roadmap places 013 in M5 and 015 in M2, but principle V (audit in the same transaction) and 002/004's authz dependencies need their slices from M1 (see section 3).
- **007 needs 011/012** in M3 although they are scheduled in M4: use Contracts + minimal implementations.

### 16.5 Supply chain

- Nothing in the dependency inventory is Verified and no versions are locked. Verify at version-lock in M0.
- Licence unknown or unverified: Argon2 library (decide in M2), breached-password list, offline GeoIP DB, PDF library, SAML library (R3), template engine (S4), StackExchange.Redis vs Valkey compatibility, OIDF conformance suite, OpenAPI client generator.
- Copyleft kept at arm's length: HAProxy (GPL-2.0), Grafana (AGPL-3.0), k6 (AGPL-3.0).

---

## 17. Immediate next steps

1. Owner decisions D2, D3, D5 (needed by M0).
2. Fix the spec defects in 16.3 (especially cycles, schema ownership and the four copied data models).
3. Run spikes S1–S3 first (critical path), then S4. Update ADR-002/003/006/007 and the dependent specs' clarifications.
4. Resolve remaining R1 clarifications, run `pwsh scripts/check-spec-completeness.ps1 -Strict`, then move plans from Draft to Accepted and regenerate tasks.
5. Start **M0**: module 000 tasks T001–T022 (solution layout, health, RFC 9457 errors, correlation id, layered config, pipeline behaviours, CI with licence/vuln/secret/SBOM gates, Docker Compose).
6. Verify and lock dependency versions in `docs/compliance/dependency-inventory.md`.

---

## Source map

| Topic | Source |
|---|---|
| Non-negotiable rules | `.specify/memory/constitution.md` |
| Scope, milestones, AC gates | `docs/requirements/release-roadmap.md`, `docs/requirements/traceability-overview.md` |
| NFRs, roles | `docs/requirements/nfr-catalogue.md`, `docs/requirements/SRS.md` |
| Architecture | `docs/architecture/*.md`, `docs/architecture/adr/`, `docs/architecture/spikes/` |
| Operations | `docs/operations/*.md`, `docs/operations/runbooks/` |
| Quality | `docs/quality/*.md` |
| Per-module detail | `specs/NNN-slug/{spec,plan,data-model,tasks,quickstart}.md`, `contracts/` |
