# Release roadmap and milestones

> **Status:** Baseline · **Last updated:** 2026-11-19 · **Source:** spec-pack-plan.md, Parts H, I
> Values marked *(proposed)* are recommended defaults awaiting owner confirmation (see `docs/requirements/open-questions.md`).

## 1. Release definition (resolves finding F-01)

**Release 1 = all P0 requirements + {TOTP, OIDC federation, basic ABAC, key lifecycle, sessions, audit}.** Remaining P1 items form the scheduled **R1.1** backlog; passkeys, SCIM, advanced ABAC and advanced monitoring are **R2**; SAML, advanced federation and risk-based authentication are **R3**.

### 1.1 Scope (owner decision D3, confirmed 2026-11-20): no cut line
Release 1 is the definition above and **everything specified for R1 stays in R1**, including device lock with all three approval modes, the authenticator contract (FR-MFA-008), USR-010 and USR-017, and the full reporting core. There is no pre-agreed cut line. The consequence is a longer R1: the milestone estimates below sum to roughly 9–10 months for one developer working with AI, and M3–M4 are larger than first estimated. They are re-validated at the M0 exit and the **schedule** (not the scope) is adjusted then.

## 2. Milestones

Each milestone has an exit gate. Estimates are relative effort (S ≈ days, M ≈ 1–2 wks, L ≈ 3–4 wks, XL ≈ 5+ wks) for one developer using AI agents, **(proposed)**, to be validated after M0.

| M | Name | Scope | Exit gate | Size |
|---|---|---|---|---|
| M0 | Spikes and foundations | S1–S4 write-ups and prototypes. Module 000 (solution, CI, Compose, arch tests, error model, observability) | ADR-003/006/007 accepted. CI green with license, vuln, secret, arch gates. `docker compose up` works | L |
| M1 | Tenancy core | 001 + 002 (organization resolution, RLS, bootstrap, platform admins) + isolation test harness | AC-001/002/003 pass. Isolation suite wired as a reusable fixture | L |
| M2 | Identity core | 004 + 003 + 015 (users, credentials, notifications, audit write path) | AC-010/011/020 pass. Redaction corpus green | XL |
| M3 | Keys and protocol | 006 + 007 + 008 (+ basic 009 login page) | AC-004–009/018/019 pass. OIDF conformance (Basic OP) passes. Rotation under load test | XL |
| M4 | Authn depth | 009 full, 010, 011 (incl. device lock, FR-SES-005..012), 012 | AC-012/016 pass. Session/cookie security test. Device-lock scenarios AS-SES-08..17 pass | L (grows; re-estimate after M3) |
| M5 | Authorization and units | 013 + 005 | AC-014/015 pass. Policy lifecycle demo | L |
| M6 | Federation | 014 | AC-017 pass with Google, Entra ID and a second Synvro | M |
| M7 | Console and Account Portal | 016 remainder + 017 + 018 + 020 core | E2E flows pass. A11y audit pass. Every admin API has a Console path | XL |
| M8 | Hardening and operations | 021, security acceptance (§13.1), load tests, restore/key-recovery drills, pen-test of isolation | AC-023/024/025 pass. All §18 criteria met. **Release 1 candidate** | L |
| M9 | R1.1 | 019, device flow, email OTP, PDF reports, SMS interface, 022 social login providers, signup items and avatar (004), captcha interface (009), magic link (010), storage provider interface (019) | Per-feature gates | M (grows; re-estimate after M0) |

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

## 3. Release 2 and 3 outlines

| Module | Key requirements to carry forward | Dependencies and open questions |
|---|---|---|
| 100 Passkeys and security keys | WebAuthn/FIDO2 via fido2-net-lib (MIT): passwordless passkeys, security keys as 2nd factor or passwordless, synced vs device-bound flags, discoverable credentials, multiple per user, attestation policy (`none` default), user verification, revoke, passkey-only policy, recovery path (not weaker than the strongest factor) | RP ID per organization hostname (**organization host change would invalidate passkeys**, which needs a policy and a warning), 009/010 extension points |
| 101 SCIM 2.0 | `/scim/v2` Users/Groups/ServiceProviderConfig/ResourceTypes/Schemas, filter/pagination/PATCH/bulk, idempotency by `externalId`, per-organization bearer credential (OAuth client), mapping, provisioning log | Interop suites against Entra ID and Okta test tenants, filter grammar parser (custom) |
| 102 Advanced ABAC | Policy testing at scale, decision explanations, OPA sidecar adapter behind `IPolicyEngine` | OPA license/deployment, latency budget |
| 103 Security monitoring | Credential-stuffing and abnormal-token detection rules, alert routing, incident records | Needs R1 security-event schema stability |
| 104 Phone OTP | SMS and voice OTP and phone login behind the 010 authenticator contract, provider abstraction, anti-pumping quotas and cost ceilings, `restricted` classification | Generic HTTP adapter first; one vendor adapter after licence check |
| 106 Authentication policy | Allowed methods, assurance classes (single, multi-factor, phishing-resistant), per-unit/group/app/user tightening, admin requirements, no-downgrade rules, simulation | `acr` URIs decided (`sf`, `mfa`, `phr`); default admin requirements decided |
| 200 SAML 2.0 | IdP and SP, metadata, signed/encrypted assertions, SLO, cert rotation, SAML→OIDC bridge | **Library/licensing spike first** (ADR-017) |
| 201 Advanced federation | Cross-organization trust (explicit, audited), identity brokering chains | Isolation proof obligations (BR-006) |
| 202 Risk-based auth | Scoring from device, geo, velocity, impossible travel, adaptive step-up | Privacy impact assessment, needs offline GeoIP |
| 105 Mobile push | Push approval with number matching, signed approval from a hardware-backed key, fatigue controls, SDK; reuses the ADR-019 device key | Protocol plus iOS/Android SDKs and sample app (no store app); SDKs are MIT (ADR-015); APNs/FCM terms to verify |
| 107 LDAP and AD sync | Per-organization LDAP/AD sync of users and groups (LDAPS/StartTLS), mapping, dry-run, optional pass-through bind, optional read-only LDAP facade | LDAP client library and licence; is the facade in R2 |
| 108 External DB syncers | Scheduled read-only sync from an external SQL database into an organization, idempotent by external id | Query shape (templates versus free SQL), driver licences |
| 109 RADIUS authenticator | RADIUS password or second factor behind the FR-MFA-008 contract, challenge support, failover | Library or own implementation, RadSec default |
| 110 MCP/agent OAuth and DCR | Protected-resource metadata, PKCE S256, RFC 8707, dynamic client registration (RFC 7591) off by default with quotas and audit | Depends on spike S1 |
| 203 Kerberos/SPNEGO | Integrated Windows sign-in per organization | Linux Kerberos libraries; demand check |
| 204 CAS server | CAS 3.0 endpoints, exact-match service registry, single logout | Demand check; library versus own |
