# Threat model

> **Status:** Baseline (to be reviewed in M0 and at every release) · **Last updated:** 2026-11-19 · **Source:** spec-pack-plan.md, Part F9
> Values marked *(proposed)* are recommended defaults awaiting owner confirmation (see `docs/requirements/open-questions.md`).

Abuse cases referenced by module specs. Each has its primary controls; specs must show the corresponding scenario.

| ID | Abuse case | Primary controls |
|---|---|---|
| AB-01 | Host header spoofing to reach another organization | Trusted-proxy rule, strict host match, 421 on unknown, no fallback |
| AB-02 | Cross-organization token replay (token from organization A accepted by B) | `iss` per organization, audience validation, `kid` organization-bound JWKS, resource-server lib checks `iss` allow-list |
| AB-03 | IDOR across organizations through admin API IDs | Organization in path, L2/L4 isolation, 404 not 403 for foreign ids |
| AB-04 | Open redirect / redirect-URI confusion | Exact match, no wildcards, `iss` parameter in responses (RFC 9207), logout URI validation |
| AB-05 | Authorization code interception / injection | PKCE `S256` mandatory (a confidential web application may be registered without it, FR-APP-010), single-use short code, bound to client and redirect URI |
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
| AB-21 | Break-glass abuse | Two distinct non-requester approvers (one a platform owner), mandatory reason and ticket, step-up, 4 h limit, organization-owner notification and revoke, credentials never exposed, every read audited, user notification |
| AB-22 | Backup theft | Encrypted backups, OpenBao unseal keys separate from data backups |
| AB-23 | Stolen credentials, session cookie or refresh token used from an attacker-controlled device while device lock is enabled | Device proof (signature with a non-extractable device key over a server challenge) required for sessions, SSO continuation, code and refresh under `enforce`; device state re-checked on every refresh; fail closed; generic `device_not_authorized` |
| AB-24 | Device enrollment abuse: self-approval, social-engineered or stolen approval, enrollment-code theft or reuse, key export, approval flooding | Device cannot approve itself; approval by `device.approve` holder or an already `Approved` device with proof; single-use hashed enrollment codes with short TTL bound to the user; `max_devices_per_user`; pending expiry; rate limits; notifications to user and approvers; every transition audited |
| AB-25 | SMS/voice OTP abuse: SMS pumping and toll fraud, SIM swap, OTP interception or phishing, number enumeration | Per-destination/IP/account/organization quotas, country and prefix allow-list, cost ceiling with alert, uniform responses, SMS/voice classed `restricted` and forbiddable by policy, short single-use hashed codes, re-authentication to change a number |
| AB-26 | MFA fatigue and push bombing; approval phishing | Number matching and context display, prompt rate limit and cooldown, lockout after repeated denials, "this wasn't me" security event, short expiry, signed approval from a hardware-backed key |
| AB-27 | WebAuthn ceremony abuse and authentication downgrade: origin or relying-party id confusion, attestation spoofing, credential cloning, forced fallback to a weaker method or recovery | Server-side origin and RP id validation, attestation policy and AAGUID allow-list, signature-counter and backup-flag checks, policy by assurance class (never weaker fallback), recovery no weaker than the strongest enrolled factor, re-authentication to remove a factor |

## STRIDE by trust boundary

| Boundary | Spoofing | Tampering | Repudiation | Info disclosure | DoS | Elevation | Abuse cases |
|---|---|---|---|---|---|---|---|
| Browser ↔ Auth host | Session fixation, host spoofing | Open redirect, form tamper | Missing login audit | User enumeration, XSS | Login flood | Auth bypass via step-up skip | AB-01, 04, 09, 10, 12, 18, 23, 24, 25, 26, 27 |
| Console/Account BFF ↔ API | CSRF, forged BFF identity | Parameter tampering, IDOR | Unaudited admin action | Overbroad responses | API flood | Role self-grant | AB-03, 14, 18 |
| Client app ↔ Protocol endpoints | Stolen code/refresh token | PKCE downgrade | Token issuance not traceable | Token leakage in logs | Token endpoint flood | Scope escalation | AB-02, 05, 06 |
| API ↔ PostgreSQL | Wrong organization context | Audit rewrite | DBA actions | Cross-organization read | Heavy queries | Bypass of RLS | AB-03, 15, 19 |
| API ↔ OpenBao | Fake vault endpoint | Key substitution | Unlogged key use | Key export | Vault outage | Policy widening | AB-13, 22 |
| API ↔ Valkey | Cache poisoning | Counter reset | n/a | Cached PII | Eviction storm | Deny-list bypass | AB-10, 19 |
| Federation callbacks / outbound HTTP | Mix-up attack | Claim tampering | n/a | SSRF to internal | Slow-loris upstream | Account takeover via link | AB-07, 08, 16 |
| Webhooks (outbound) | Forged delivery | Payload tamper | Replay | Secret leak | Retry storm | n/a | AB-16, 17 |
| Build and supply chain | Typosquatted package | Image tampering | n/a | Secret in repo | n/a | Compromised CI | AB-20 |
| Admin break-glass | Shared account use | n/a | Denied access | Organization data exposure | n/a | Abuse of grant | AB-21 |

## Process

1. Re-run STRIDE for each new trust boundary or externally-reachable endpoint in a module's `plan.md`.
2. New abuse cases get the next free `AB-nn` id and must be cited by at least one spec scenario and one test.
3. Release gate: every AB-id is cited by ≥ 1 spec and ≥ 1 automated test (checked by `scripts/check-spec-completeness.ps1`).