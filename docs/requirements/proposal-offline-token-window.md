# Proposal: the window in which a revoked access token still works

**Status:** **Option B accepted by the owner on 2026-12-06** ("I accept your recommendation": keep 10 minutes; online check for sensitive operations; caching of a positive answer at most 30 seconds; fail closed; no feed in R1). **The 10-minute lifetime is unchanged.** Step 1 (the introspection tests) was authorized and is done, see "Result of step 1"; steps 2 to 4 (the resource-server contract and helper) are not built. Gap G-44, last open product item.

## What is true today
- Access tokens are signed JWTs (`DisableAccessTokenEncryption`), lifetime **10 minutes** (`ProtocolExtensions.cs`, `SetAccessTokenLifetime`). Refresh tokens rotate; sessions and families can be revoked.
- A resource server that checks the signature against our JWKS accepts the token until `exp`, however we revoke the session, the user, the family or the key. We cannot reach into that server. **Everything below that says "10 minutes" is this window.**
- Our own surfaces check state: the admin API and `userinfo` (tested: a revoked token is 401, AS-OID-05), the token endpoint, the Account Portal. Revoking a signing key removes it from the published keys and the admin API refuses tokens it signed (shown on the Compose stack, `compose-platform-key-check.py`).
- `POST /connect/introspect` exists (RFC 7662), for confidential clients, and a revoked access token is `active:false` there (AS-OID-05, test `A_revoked_access_token_is_inactive`). The same bound-device re-check applies at introspection (AS-OID-15).

## Does introspection work with our JWT configuration?
**Partly proven, partly not.**
- **Proven:** it answers inactive for a token revoked by its own id (the revoke endpoint), because OpenIddict keeps a token entry for each access token and checks it when it validates (the entry check is what `A_revoked_access_token_is_inactive` exercises).
- **Not proven, to be tested before anything is promised to applications:** that introspection is inactive after (a) an administrator ends one user's sessions and tokens, (b) a sign-out of everyone, (c) a revoked signing key, (d) a suspended organization or user, (e) a suspended device. For (a), (b) the token rows are revoked by the sweep; the sign-out of everyone sets a time gate at once but the gate is read by session lookups, not (as far as the code shows) by introspection, so introspection could stay `active:true` until the Worker sweep has reached those tokens (seconds in the Compose runs; alerted when stalled: `SignOutSweepStalled`). For (c) validation would fail on the signature, which should answer inactive. I would add one test per case and report the result before this proposal is accepted; it needs no contract change.
- **Not a cheap check:** introspection is one HTTP call to us per check, and it is limited (client authentication limits, AS-OID abuse limits apply to it).

## The three options
| | A. 5 minutes | B. Keep 10 minutes; online check for sensitive operations (the owner's preference) | C. A revocation feed |
|---|---|---|---|
| What it is | `SetAccessTokenLifetime(5 min)` | Resource servers call introspection (or a lighter "check" route) before an action they classify as sensitive; ordinary reads use the signature | We publish revocations (ids, session ids, a "not before" per user and per organization, revoked key ids) in a pull feed or push events; resource servers keep a local deny list |
| Window for **offline** checks | 5 min | 10 min for ordinary calls, **0** for the sensitive ones | Seconds to a minute, the feed's polling or delivery time, **only for servers that consume it** |
| Window for a revoked signing key | 5 min offline (a server that refetches JWKS drops the key at its cache expiry, which is its own setting) | as today for ordinary calls; sensitive ones are refused at once | Same JWKS caveat; the feed can name the key |
| Work for **us** | One setting; the per-application setting (FR-OID-005) stays within its ceiling | A documented contract; confirm the five cases above; maybe a smaller "check" route (below) | A new endpoint, storage, retention, authentication, ordering and replay rules, tests, runbook. The largest option. |
| Work for **applications** | None, but twice the refresh calls | Decide which operations are sensitive and call us for them | Implement a consumer and keep a deny list; the standards for this (Shared Signals, CAEP) are heavy and not R1 scope |
| Load on us | About double the refresh traffic from every application | Introspection calls only for sensitive operations (a fraction of traffic), each hitting the database | Feed reads; small, but it is a new always-on service |
| If we are down | Refresh fails sooner: sessions end within 5 minutes of an outage instead of 10 | Application chooses fail-open or fail-closed for the sensitive operation. **Recommended: fail closed.** Ordinary calls are unaffected | A server with a stale feed keeps its last deny list; it can only err open |
| Compatibility | Breaking only for code that assumed 10 minutes; shorter lifetimes are normal | None for existing applications (opt-in) | None until adopted |
| Revocation takes effect at the identity server | Immediately, as today | Immediately, as today | Immediately, as today |

## What we can enforce and what needs the application
| Concern | Our server can enforce | Needs the resource server |
|---|---|---|
| Refuse a revoked token at `userinfo`, the admin API, the Account Portal, refresh, introspection | Yes (introspection: after the five checks above) | |
| Stop issuing new tokens to a revoked session or user | Yes | |
| Shorten the lifetime of what we issue (A) | Yes | |
| Make an offline check refuse a revoked token before `exp` | **No** | The server must introspect (B) or consume a feed (C) |
| Decide which operations are sensitive and fail closed when we are unreachable | | Yes; we can document and give a helper (FR-OID-009, the resource-server helper) |
| Cache JWKS no longer than a set time | We can send `Cache-Control` | The server must honour it |

## Caching and an unavailable authorization service (option B)
- A positive introspection answer may be cached by the application for **at most 30 seconds** (my recommendation; it is part of the window, so state it in the contract) and never past `exp`. A negative answer need not be cached.
- If introspection cannot be reached: sensitive operations are refused (fail closed); ordinary calls continue on the signature. The helper should implement this so applications do not choose it by accident.
- We should run introspection on a read path that does not take a write lock and is rate limited per resource server, so that a spike of sensitive calls cannot reach the token endpoint's budget (the current limit counts failed client authentications, not successes).

## Result of step 1 (2026-12-06, real PostgreSQL, `Introspection_is_inactive_for_an_access_token_ended_in_any_way` and `Introspection_is_inactive_after_the_sign_out_gate_even_before_the_sweep`)
- Inactive after: an administrator ends a user's tokens (suspension), a session ends, an application is disabled, and the Worker's sweep has run. Access and refresh token each. **Passed first time.**
- **Found: after a sign-out of everyone, introspection (and `userinfo` and refresh) still said active until the Worker's sweep reached the token; only the admin API read the gate.** Fixed in the token validation step (`SignOutGateOnTokens`, no contract change; a sign-out before the sign-in changes nothing). The window for that case is now zero at the identity server.
- **Not tested here:** a revoked signing key and a suspended organization, user or device through the whole stack. The signing key is shown only for the admin API (`compose-platform-key-check.py`); introspection after a key revocation, and after suspension of the organization, remain to be checked on the Compose stack.

## Recommendation
**Option B, as the owner leans, with these parts and in this order:**
1. Run the five introspection checks above as tests, on real PostgreSQL. If one answers `active:true` for a revoked token, fix that first (gate in the introspection path), because B is only as good as introspection is.
2. Document the contract for resource servers: what is sensitive is theirs to decide; check with introspection; cache up to 30 seconds; fail closed. Add it to the resource-server helper (FR-OID-009).
3. Keep 10 minutes. Revisit A (or a per-application shorter ceiling, FR-OID-005) only if an operator needs it for one high-risk application: it is already a per-application setting.
4. Do **not** build C in R1. Record it as an R2 candidate with CAEP/Shared Signals; say in the runbooks that an incident leaves a window of up to 10 minutes for applications that only verify signatures.

## Decision needed from the owner
1. Accept B with the steps above (or choose A or C).
2. The 30-second ceiling on caching a positive answer.
3. Fail closed for sensitive operations as the documented default.
4. Whether step 1 (tests, no contract change) may start now.

## Not changed by this proposal
Lifetime (10 minutes), the refresh and session rules, the admin API, any contract.
