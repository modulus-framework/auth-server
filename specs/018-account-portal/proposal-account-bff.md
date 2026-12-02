# Proposal: the Account Portal's BFF and first screens (FR-ACC-001, FR-ACC-002)

> **Status: accepted by the owner 2026-12-02 as written (D1 to D9). Nothing is built yet.** The accepted requirement is `spec.md`; this proposal fills what `plan.md` leaves open so the build can start. Where it changes the spec, it says so.

## 1. Starting point (checked in the repository, 2026-12-02)
- The Console BFF (`src/Bff/Synvro.Bff`, 784 lines) is tied to the Console: paths `/bff/*`, the Console's cookie, one configured client id, `/admin/v1` as the proxied API, sessions in `bff.sessions`, the secret read for the organization's admin sign-in client.
- Built on the platform side: the per-organization portal client (`system_purpose = account-portal`) with the `account` scope; `/account/v1/password:change` (bearer, scope, portal-client-only, live session, second step, rate limit; mutation-checked 2026-12-02). OpenBao already has the policy and AppRole `synvro-portal-bff`, and the web policy can read `organizations/+/account-portal-client`.
- Not built: the portal's BFF, reading the portal secret (G-07: no rotation either), the screens (`web/account` is a shell with ten section names and no data), and every `/account/v1` API except the password change.

## 2. What exists to show, and what does not
Of the ten sections of FR-ACC-001, only **password change** has an API. Profile, MFA management, sessions, devices, consents, login history, linked accounts, data export and deletion need `/account/v1` APIs in modules 004, 010, 011, 012, 014 and 015 that are not specified in detail, and consent (012) and federation (014) are not built. So the first slice is the BFF, sign-in and sign-out, the shell with navigation and the **password screen**; every other section stays a placeholder that says it is not available, and is added with its API.

## 3. Proposed decisions (the owner confirms or changes each)
| # | Question | Proposal | Why |
|---|---|---|---|
| D1 | How to build the BFF | Generalize `Synvro.Bff` into one implementation with two **profiles** (Console, Account): path prefix, cookie name, client lookup, proxied target (`/admin/v1` or `/account/v1`), scopes. No second copy of the security code. | One audited path for sign-in, PKCE, CSRF, origin checks, token handling and expiry. A copy would drift. |
| D2 | Cookie | `__Host-synvro_account`, separate from the Console's. The two never share a session, even on the same host. | ADR-007 (sessions never cross). |
| D3 | Paths | Sign-in starts at `/account/bff/login`; the callback is `/account/callback`, because the registered redirect URI is exactly `https://{host}/account/callback` (spec 018 section 7); then `/account/bff/user`, `/account/bff/logout` and `/account/bff/api/*`, which goes to `/account/v1/*`. | Changing the registered URI would need a migration of every portal client. |
| D4 | Session storage | `bff.sessions` gets a `profile` column (`console`, `account`), part of the lookup key, set by a forward-only migration with default `console`. | A cookie of one profile must never open the other's row. |
| D5 | Secret | Read from OpenBao with the `synvro-portal-bff` AppRole, **in the web host's process** unless the owner wants a separate BFF service. Read at sign-in, forgotten when the token endpoint refuses it (as the Console does). | ADR-007 allows either; a service adds a deployment with no gain at this size. ~~The web policy already has the path.~~ **Wrong:** the web role could only write that path. On 2026-12-02 the owner chose, knowing this, that the web host reads it: the policy now grants `read` (`deploy/openbao/policies/synvro-web.hcl`), and the policy test says so. |
| D6 | Scopes requested | `openid profile email account`. | Spec 004 owner decision 2026-12-01. |
| D7 | Recent authentication | The BFF asks for `max_age=300` for the password screen only; the API already requires the current password. Other sections decide with their APIs. | Avoids a second prompt that adds no proof for the password change. |
| D8 | Serving | The SPA is served under `/account` on each organization host with the Console's CSP, no tenant JS. Not served for the Platform Organization (it has no Account Portal). | FR-ACC-002; spec 018 section 7. |
| D9 | Sign-in limits | The Console's limit per organization and client address, counted in the shared store. | ADR-009. |

## 4. Tasks (each test first, build green after each)
- **T-ACC1** Generalize `BffOptions`, `BffTenant` and the endpoints into profiles; the Console behaves exactly as before (its tests and `compose-console-check.py` are the guard). Migration for `profile`.
- **T-ACC2** Account profile: login, callback, user, logout, CSRF, proxy to `/account/v1`; reads the portal secret. Tests on a real database and OpenBao: AS-ACC-02 (CSRF `403 csrf.invalid`, own-origin check, never another organization's data, Console cookie refused on the account paths and the reverse).
- **T-ACC3** Serve `web/account` under `/account` with the CSP; tests for headers.
- **T-ACC4** The password screen and the shell (navigation, session state, forced `must_change` is handled by the sign-in, not the portal); typed client from the account OpenAPI; web tests and axe.
- **T-ACC5** `compose-account-check.py` (sign-in as a tenant user through the stack, change password, old password refused, other session ended) and its CI step; Chromium run like the Console's.
- **T-ACC6** Documents: `deployment.md`, runbook note on the portal secret, status, gaps (G-07 stays open for rotation).
- Later, one per API: profile, MFA, sessions, consents, history, export and deletion, as their modules specify them.

## 5. Not decided here
Secret rotation (G-07). Languages other than English. The sections without an API (section 2).

## 6. Risks
Generalizing the BFF touches the Console's sign-in, which works and is checked end to end: T-ACC1 must leave its tests and the Compose and browser checks unchanged. The portal secret is read by the web host, which already holds the Console's.
