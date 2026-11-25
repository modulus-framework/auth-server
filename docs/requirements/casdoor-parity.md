# Casdoor parity

> **Status:** Baseline · **Date:** 2026-11-21 · Source: owner instruction to offer Casdoor-like features, with Casdoor's tenant model (ADR-021) and BRS-v1.1 A-18. R1 scope is unchanged (D3).

Legend: **Covered** = specified already; **Planned** = outline spec or planned extension added by A-18; **Covered differently** = same need, met in a way that keeps the constitution; **Out of scope** = recorded non-goal.

| Casdoor capability | Synvro | Spec | Release |
|---|---|---|---|
| Organizations (tenants) and applications | Covered (Organization, Application) | 001, 008 | R1 |
| Users, groups, invitations | Covered (Units hold members and groups) | 004, 005 | R1 |
| Roles and permissions (RBAC/ABAC) | Covered, own engine with an OPA seam | 013, 102 | R1 / R2 |
| OAuth 2.0 / OIDC provider | Covered (OpenIddict) | 007 | R1 |
| Generic OIDC and Google/Entra federation | Covered | 014 | R1 |
| GitHub, Apple, Facebook, GitLab, WeChat and other OAuth providers | Planned | 022 | R1.1 |
| TOTP and recovery codes | Covered | 010 | R1 |
| Email OTP | Covered | 010 | R1.1 |
| Magic link | Planned | 010 extension | R1.1 |
| SMS and voice OTP | Covered (interface R1, providers R2) | 104 | R2 |
| WebAuthn and passkeys | Covered | 100 | R2 |
| Push approval | Covered | 105 | R3 |
| RADIUS | Planned | 109 | R2 |
| Captcha | Planned (interface) | 009 extension | R1.1 |
| SAML IdP and SP | Covered (outline) | 200 | R3 |
| SCIM | Covered (outline) | 101 | R2 |
| LDAP and AD sync, LDAP server | Planned | 107 | R2 |
| External DB syncers | Planned | 108 | R2 |
| Kerberos / SPNEGO | Planned | 203 | R3 |
| CAS server | Planned | 204 | R3 |
| MCP / AI agent OAuth, dynamic client registration | Planned | 110 | R2 |
| Signup items (forms) and avatar | Planned | 004 extension | R1.1 |
| Resources (file storage) | Planned (storage provider interface for assets and avatars) | 019 extension | R1.1 |
| Login page themes | Covered (CSS variables and sanitised templates) | 019 | R1.1 |
| Free-form custom HTML/JS on login pages | **Covered differently**: no tenant script; CSP and XSS baseline | 019, security-baseline | n/a |
| Sessions, tokens, audit records, webhooks | Covered | 011, 007, 015, 016 | R1 |
| Multi-language UI | Covered | 003, 019 | R1 / R1.1 |
| Account portal and admin console | Covered | 018, 017 | R1 |
| OpenAPI documentation | Covered (contract-first) | 016 | R1 |
| Kubernetes / Helm | Planned (optional); Compose stays the reference | 021 extension | R2 |
| Casbin policy engine | **Covered differently**: own engine, OPA adapter in 102 | 013, 102 | R1 / R2 |
| Wildcards in redirect URIs, CORS, policies | **Covered differently**: exact match only, deny by default (Constitution II) | 007, 008 | R1 |
| Users or applications shared across organizations | **Covered differently**: only explicit, audited trust | 201 | R3 |
| Global admin reading organization data | **Covered differently**: break-glass only (D4) | 002, 013 | R1 |
| Payments, products, plans, subscriptions | **Out of scope** (not identity; commercial SDKs conflict with the licence rules) | n/a | n/a |

## Enterprise-edition review (2026-11-22)
Check of the Casdoor Commercial and Enterprise feature list against the spec pack. "Covered" means a spec or outline exists; code status is in each module's `tasks.md`.

| Capability | Status | Spec | Release |
|---|---|---|---|
| Leaked and weak password checks, credential stuffing defence | Covered | 004, 009, 010, 103 | R1 / R2 |
| New-device alerts, unusual-session detection | Covered | 011, 015 | R1 |
| New-location alerts, risk-based and adaptive authentication | Covered (outline) | 202 | R3 |
| Push MFA | Covered (outline) | 105 | R3 |
| Exclusive sign-in (concurrent-session limit, `block` or `evict-oldest`), idle timeout | Covered | 011 (FR-SES-002) | R1 |
| Signing-key rotation | Covered | 006 | R1 |
| ABAC | Covered | 013 (basic), 102 (advanced) | R1 / R2 |
| User syncers (LDAP/AD, external databases), SCIM 2.0 | Covered (outline) | 107, 108, 101 | R2 |
| MCP gateway authorization (OAuth for MCP, dynamic client registration) | Covered (outline) | 110 | R2 |
| OpenTelemetry, tamper-evident audit (hash chain) | Covered | 000, 021, 015 | R1 |
| Delegated administration | Covered (Unit administrators) | 005, 013 | R1 |
| Device approval and cryptographic device enrolment | Covered | 011 | R1 |
| Passkeys / FIDO2 | Covered (outline) | 100 | R2 |
| SAML, CAS, LDAP server, RADIUS, Kerberos | Covered (outline) | 200, 204, 107, 109, 203 | R2 / R3 |
| Break-glass (platform access to organization data) | Covered | 002 | R1 |
| **Inactive-account disabling** (auto-disable after N idle days) | **Gap** | none; proposed extension of 004 account lifecycle | R1.1 |
| **SIEM forwarding** (CEF, LEEF, syslog stream) | **Gap** (audit export and webhooks exist) | none; proposed extension of 015 | R2 |
| **Access reviews** (periodic recertification of roles and group membership) | **Gap** | none; new outline proposed | R4 |
| **Separation of duties** (conflicting-role rules) | **Gap** | none; proposed extension of 013 | R4 |
| **Privileged account management** for customer organizations (vault, session recording) | **Gap** (only platform break-glass) | none; new outline proposed | R4 |
| **AI agent governance**: per-tool permissions, tool-call records, human approval of tool calls | **Gap** (110 covers OAuth, scopes and revocation only) | none; extend 110 or a new outline | R5 |
| **X.509 / smart-card user login** (client-certificate authentication of users) | **Gap** (mTLS exists for application clients only) | none; new outline proposed | R3 |
| **HSM / PKCS#11** key storage | **Partial** (key-provider abstraction in 006, no PKCS#11 provider specified) | 006 | R4 |
| **Hardware OTP tokens** (HOTP/YubiKey OTP; FIDO2 is covered) | **Gap** | none; extension of 010 | R3 |
| **Legacy-application form autofill** (browser extension or desktop agent) | **Gap**, probably out of scope | none | to decide |

The pasted proposal's R4 (governance) and R5 (AI identity) releases do not exist in `release-roadmap.md`. They would be added when the owner decides to take the gaps above; nothing is added to the roadmap until then.
