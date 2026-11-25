# BRS v1.1 — Amendments to the v1.0 baseline

> **Status:** Draft amendments awaiting owner confirmation · **Date:** 2026-11-19
> The baseline is [`BRS-v1.0-original.md`](BRS-v1.0-original.md). This document is a **change set**: v1.1 = v1.0 + the amendments below. Unlisted text is unchanged. Rationale for each change is in [`BRS-review.md`](BRS-review.md) (finding IDs F-nn).

## 1. Amendments to existing requirements

| # | BRS ref | Change | Finding |
|---|---|---|---|
| A-01 | §14 Release scope | Release 1 is defined as **all P0 requirements plus TOTP, OIDC federation, basic ABAC, key lifecycle, sessions and audit**. Remaining P1 items form a scheduled **R1.1**; passkeys, SCIM, advanced ABAC and advanced monitoring are **R2**; SAML, advanced federation and risk-based auth are **R3**. | F-01 |
| A-02 | §13 AC-013, AC-021, AC-022 | These criteria are **release-specific gates** (R2, R2, R3), not conditions for the first production release. | F-01 |
| A-03 | BR-007 | Client IDs are unique **per organization** (composite `(organization_id, client_id)`), not per installation. | F-02 |
| A-04 | §5.14 / BR-018 | "Private keys are never returned by APIs" stands. Recovery uses OpenBao snapshots and a documented unseal/recovery ceremony, or a key-wrapped export that requires a separate recovery key; no API returns key material. | F-03 |
| A-05 | §4.1 | The Platform Organization is a real organization. The Identity Console is a confidential OIDC client of it (BFF). First-run uses a one-time setup token; setup mode is then permanently disabled. | F-04 |
| A-06 | §4.2 / BR-020 | Organization lifecycle is the state machine `Provisioning → Active ⇄ Suspended → Archived → PendingDeletion → Deleted` defined in `docs/architecture/state-machines.md`. "Deactivate" maps to *Suspended*. | F-05 |
| A-07 | §5.10 ABAC example | Organization isolation is enforced by the platform **before** policy evaluation; policies cannot widen it and the example's `organization_id` equality is illustrative only. | F-06 |
| A-08 | §5.7 / BR-017 / SEC-015 | Token strategy: short-lived JWT access tokens (default 10 min) with refresh rotation and reuse detection; reference tokens (introspection) for resources flagged sensitive; deny-list for emergencies (ADR-005). Revocation staleness for JWT resources equals the access-token lifetime. | F-07 |
| A-09 | §5.7 PAR, mTLS, Token Exchange | Support is conditional on spike S1 (what OpenIddict provides); each is a custom extension, deferred or dropped by ADR-003. | F-08 |
| A-10 | §3.1 | Platform administrators manage organization *lifecycle and configuration* but have **no access to organization end-user data** except through audited, dual-approved, time-boxed break-glass (D4 decided 2026-11-20: two distinct non-requester approvers, one a platform owner; 4 h; organization owner notified and can revoke; credentials never exposed). | F-09 |
| A-11 | §9.3 / USR "Deleted" | Deletion anonymises PII, keeps a tombstone and audit rows referencing ids only; retention classes have platform floors; legal hold overrides deletion (ADR-018). | F-10 |
| A-12 | §4.3 | Add: forwarded host headers are honoured only from configured trusted proxies; unknown host returns `421`. | AB-01 |
| A-13 | §5.5 | In R1, phone/SMS methods are interface-only; Email OTP is R1.1; WebAuthn is R2; SAML login is R3. | F-01 |
| A-14 | §12 | CSV and JSON in R1; PDF in R1.1 using an approved-licence library. | — |
| A-15 | §5.11 "Configure remembered devices" | Adds **device lock**: when an administrator enables it (organization default, tightened per unit, group, application or user), a user can sign in or obtain an authorization code or tokens only from an enrolled and approved device that proves possession of its registered key. Modes `off`, `monitor`, `enforce`. Specified in spec 011 (FR-SES-005..012) and ADR-019. R1 covers browsers; native attestation and DPoP are R2. | Owner request 2026-11-20 |
| A-16 | §5.5, §5.6 | Advanced authentication methods are added beyond TOTP and recovery codes: **passkeys and security keys** (WebAuthn/FIDO2, spec 100, R2), **SMS and voice OTP** (104, R2; interface only in R1 per A-13), **mobile push approval with number matching** (105, R3; delivered as an open protocol plus iOS and Android SDKs and a sample app, not a store-published authenticator app), and **authentication policy with assurance levels** (106, R2). Email OTP stays R1.1 (spec 010). The authenticator contract (`IAuthenticator` with capabilities, FR-MFA-008) is frozen in R1 so later methods plug in without changing the login pipeline. SMS and voice are "restricted" authenticators (NIST SP 800-63B). | Owner request 2026-11-20 |
| A-17 | Terminology throughout (§1 onwards, BR-004..007) | **Realm → Organization** (the tenant); the v1.0 **Organization** (optional boundary inside a realm, §5.4) → **Unit**. Behaviour is unchanged; ids (`FR-RLM-*`, `FR-ORG-*`) keep their prefixes. See ADR-021. | owner instruction 2026-11-21 |
| A-18 | §5 feature scope | **Casdoor-parity extension.** Adds, as R1.1/R2/R3 outline specs or planned extensions: social login providers (022), LDAP/AD sync (107), external DB syncers (108), RADIUS (109), MCP/agent OAuth and dynamic client registration (110), Kerberos/SPNEGO (203), CAS (204), signup items and avatar (004), captcha interface (009), magic link (010), storage provider interface (019), optional Helm chart (021). **Out of scope:** billing (payments, products, plans, subscriptions). R1 is unchanged (D3). See `casdoor-parity.md`. | owner instruction 2026-11-21 |

## 2. New requirement groups

| ID range | Requirement | Where specified |
|---|---|---|
| NFR-* | Measurable non-functional requirements (performance, scale, availability, DR, security, accessibility, i18n, observability, maintainability, licensing, retention) | `nfr-catalogue.md` |
| §6.6 Security baseline | ASVS L2 (L3 for token/key/session), NIST SP 800-63B password policy, Argon2id, algorithm allow-list, cookie/CSP policy, admin MFA + step-up, audit hash chain, redaction | `docs/architecture/security-baseline.md` |
| §6.7 Privacy | Data-subject export and erasure, consent records, retention vs erasure precedence, data-residency statement | ADR-018, specs 004 and 015 |
| §6.8 Operations | Upgrade/rollback policy, backup frequency, restore drills, config export/import versioning, support matrix, time sync, email deliverability guidance | spec 021, `docs/operations/` |
| §6.9 Quality | WCAG 2.2 AA for auth and account portals, i18n/RTL readiness, SBOM and signed images | NFR catalogue, specs 009, 017, 018 |
| §2.2 Product licence | Synvro is released under the **MIT** licence (D1, decided 2026-11-20) | ADR-015 |
| §17 Deliverables | Add: spec pack (`specs/`), traceability matrix, threat model, runbooks, SBOM | this repository |

## 3. Open owner decisions

See [`open-questions.md`](open-questions.md): D1 product licence (decided: MIT), D2 NFR targets, D3 R1 scope, D4 break-glass policy, D5 dev hostnames.

## 4. Approval

| Role | Name | Date | Decision |
|---|---|---|---|
| Product owner | | | |
| Security lead | | | |
