# BRS v1.0 review: findings, gaps and risks

> **Status:** Review of BRS-v1.0-original.md · **Last updated:** 2026-11-19 · **Source:** author review
> Values marked *(proposed)* are recommended defaults awaiting owner confirmation (see `docs/requirements/open-questions.md`).

Each finding has an ID (F-nn). Resolutions are the author's recommended defaults; the owner confirms or overrides them. Resolved findings are applied in [`BRS-v1.1.md`](BRS-v1.1.md).

## 1. Contradictions and ambiguities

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

## 2. Missing requirements to add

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

## 3. Licensing and dependency risks to gate (ADR-014, license allow-list in CI)

- **Grafana OSS (AGPL-3.0):** run it as a separate, unmodified service and never link it. Treat it as optional in the Compose file.
- **Valkey vs Redis:** use Valkey only (BSD-3). Pin the client library, which must be license-clean (StackExchange.Redis is MIT).
- **SAML library (R3):** **unverified.** Several .NET SAML libraries are SP-only in their open edition or dual-licensed. Shortlist (ITfoxtec.Identity.Saml2, Sustainsys.Saml2, others) and decide in a dedicated spike before R3. Don't assume.
- **Job scheduling and others:** prefer MIT/Apache-2.0 (Quartz.NET). Avoid anything with an LGPL-only core or a paid tier.
- **Radix, Tailwind, Dapper, Serilog, OpenTelemetry, Otp.NET, fido2-net-lib:** acceptable on paper. Re-verify the exact version's license at lock time.

## 4. Architectural risks to spike before locking designs

| Spike | Question | Blocks |
|---|---|---|
| **S1 OpenIddict multi-organization** | Can one OpenIddict server serve many issuers, per-organization signing and encryption keys, and per-organization client and scope stores? Options: (a) custom event handlers plus an organization-scoped store with `OrganizationId` on custom EF entities; (b) per-organization service container (Orchard Core style); (c) a thin protocol layer of your own. Also check PAR, token exchange and mTLS support. | 001, 007, 008, 011 |
| **S2 OpenBao key lifecycle** | Transit (non-exportable keys, sign via OpenBao) vs KV (key material in app memory). Latency on the token-signing hot path, and overlap and rotation. | 011 |
| **S3 RLS + EF Core** | `SET LOCAL app.organization_id` per transaction with PgBouncer/Npgsql pooling, EF global query filters and Dapper reads. Failure mode when the context is missing (must fail closed). | 001, all data modules |
| **S4 Auth portal topology** | Server-rendered Razor/minimal pages vs React SPA for login/consent pages (CSP, XSS surface, accessibility, theming without tenant JS). **Recommendation:** server-rendered login/consent, and React only for Console and Account portal. | 005, 016 |
