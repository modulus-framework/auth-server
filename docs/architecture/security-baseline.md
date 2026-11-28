# Security baseline

> **Status:** Baseline · **Last updated:** 2026-11-19 · **Source:** spec-pack-plan.md, Part F7
> Values marked *(proposed)* are recommended defaults awaiting owner confirmation (see `docs/requirements/open-questions.md`).

- **Password hashing:** Argon2id, parameters chosen by benchmark in M2 so one hash takes ≈100 ms on reference hardware, never below the floor `m=19 MiB, t=2, p=1` (OWASP minimum), per-hash random salt, optional server-side pepper from OpenBao. Rehash on login if params change. `IPasswordHasher` abstraction supports PBKDF2 verification for imports.
- **Password policy (NIST 800-63B):** min 12 chars, max ≥ 64, no composition rules, no forced periodic rotation (opt-in only), breached-password check against an offline k-anonymity list, history N=5 (configurable), reject username/email/organization-name substrings. *(As built 2026-11-28: the breached check, against a list the operator supplies and only when one is configured; username/email substrings; history, at password reset, and the organization-name rule, as decided in spec 004. Opt-in periodic rotation is not built.)*
- **Lockout:** progressive. 5 failures per 15 min per account, then lock 15 min doubling to 24 h cap. Per-IP and per-account counters in Valkey (fail-closed), uniform error text and timing (no user enumeration). A browser that completed a sign-in to the account within 90 days has its own counter and is not held by the account's lock (spec 004 section 9). CAPTCHA/proof-of-work hook is an extension point only.
- **Rate limits (token bucket, per organization + IP / client):** `/connect/token` 60/min/client, `/connect/authorize` 120/min/IP, login 10/min/IP, password reset 5/hour/account, OTP verify 5/10 min/account, admin API 600/min/principal. Returns `429` + `Retry-After`.
- **Cookies:** `__Host-` prefix, `Secure`, `HttpOnly`, `SameSite=Lax` (Strict for admin BFF), idle and absolute lifetimes from organization session policy, rotated on privilege change, bound to session id.
- **CSRF:** antiforgery for cookie-authenticated endpoints, plus `Origin`/`Sec-Fetch-Site` checks. Bearer APIs are exempt. For the SPAs (Console, Account Portal) the BFF issues a random 256-bit, per-session token returned by `GET /bff/user` (`csrfToken`) and requires it in the **`X-CSRF-Token`** request header on every `POST`, `PUT`, `PATCH` and `DELETE` through `/bff/api/*`; a missing, wrong or another session's token returns `403` with code `csrf.invalid`. The token is compared in constant time, changes at login and at any privilege change, and the SPA keeps it in memory only (never in browser storage). Server-rendered form pages (spec 009) use a hidden form field `csrf`.
- **CSP (auth pages):** `default-src 'none'; script-src 'self' 'nonce-…'; style-src 'self' 'nonce-…'; img-src 'self' data: <organization-asset-origin>; connect-src 'self'; frame-ancestors 'none'; form-action 'self' <registered redirect origins>; base-uri 'none'`. Plus HSTS preload-ready, `X-Content-Type-Options`, `Referrer-Policy: no-referrer`, `Permissions-Policy` deny-all.
- **Templates:** Liquid-style sandboxed templates (allow-listed variables and filters, no includes of arbitrary paths), output HTML-encoded, uploads limited to PNG/SVG-sanitized/WEBP with size caps and content-type sniffing, served from a separate asset origin per organization path.
- **Secrets:** client secrets stored as HMAC-SHA-256(peppered) + shown once (see "Client secret verification" below). TOTP secrets encrypted with an organization data key (AES-256-GCM, key in OpenBao Transit). Recovery codes (10, 80-bit) stored hashed. Federation secrets are in OpenBao KV by reference.
- **Admin hardening:** MFA mandatory for all admin roles, step-up (`max_age=300`) for destructive operations (organization delete, key revoke, secret reveal, break-glass), IP allow-list optional, admin sessions ≤ 8 h absolute.
- **Audit integrity:** `hash = SHA-256(prev_hash ‖ canonical_json(event))` per organization chain, anchor hash exported daily, DB role for the app has `INSERT, SELECT` only on `audit_events` (no UPDATE/DELETE), partition drop only by the retention job role.
- **Redaction:** a typed `[Sensitive]` attribute plus Serilog destructuring policy and a unit-test corpus ("canary" strings such as `Pa55w0rd!`, `eyJ…`, `-----BEGIN`) asserting they never appear in logs, audit or traces.
- **Transport:** TLS 1.2+ (1.3 preferred) at the proxy, HTTP rejected in production, internal hop to Kestrel on loopback or a private network.

## Mapping to OWASP ASVS

Target **ASVS 4.0.3 Level 2** across the platform, **Level 3** for the token, key and session modules (NFR-SEC-001). The chapter-by-chapter checklist is maintained in `docs/quality/security-test-plan.md` and signed off at M8.

## Client secret verification (decision, proposed 2026-11-20)
Client secrets are 256-bit random values, so a fast keyed hash is sufficient (a slow password hash is for low-entropy human passwords). The `private_key_jwt` method is preferred where the client can use it.
- **Storage:** `HMAC-SHA-256(pepper[pepper_id], secret)` plus `pepper_id`. Comparison is constant-time. Secrets are shown once and never logged.
- **Pepper availability:** each instance loads the current pepper(s) from OpenBao at start-up and keeps them in process memory, refreshing on a schedule. An OpenBao outage therefore does not affect verification on running instances. A new instance cannot become ready without them (`/health/ready` fails, so the proxy keeps it out of rotation), which is fail-closed.
- **Rotation:** two peppers may be valid during rotation. A secret verified under the old `pepper_id` is re-hashed under the current one. Compromise response is in `docs/operations/runbooks/key-compromise.md`.
- **Abuse limits:** failed client authentication is rate-limited per client and per IP (ADR-009 strict-mode counters), and audited without the presented value.

## Device lock (summary)
Administrator-enabled device-bound access is specified in spec 011 and ADR-019: `off | monitor | enforce`, proof of possession of a non-extractable device key, approval workflow, binding of sessions and refresh families to the device, fail closed.
