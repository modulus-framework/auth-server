# Feature Specification: Sessions and devices

**Spec ID**: `011-sessions-devices`  
**Release**: R1  
**Status**: Accepted, implementation-ready  
**BRS sources**: §5.11, BR-013, AC-016, BRS-v1.1 A-15  
**Depends on**: 004  
**Last updated**: 2026-11-20

> Behaviour and constraints only; implementation lives in `plan.md`. Terms follow `docs/requirements/glossary.md`; state names follow `docs/architecture/state-machines.md`.

## 1. Purpose and boundary
Server-side sessions with idle/absolute lifetimes and concurrency limits, listing and revocation, unusual-session detection, login notifications, and cryptographically-enrolled device registration with an administrator-controlled **device lock** (BRS-v1.1 A-15, ADR-019): when enabled, a user can sign in or obtain tokens only from an enrolled, approved device.

- **Owns:** sessions (sessions, device registrations, device policies, enrollment codes)
- **Does not own:** anything assigned to another module in `docs/architecture/modules-and-boundaries.md`.

## 2. User stories
### US1 — View and revoke my sessions (P0)
As an end user, I want to see where I am signed in and revoke a session so that I can cut off a lost device.
**Independent test:** demonstrable on its own via `quickstart.md` step 1.

### US2 — Admin revokes sessions (P0)
As a security administrator, I want to revoke a user's sessions so that I can contain an incident.
**Independent test:** demonstrable on its own via `quickstart.md` step 2.

### US3 — Lock access to approved devices (P0)
As a security administrator, I want to require that users sign in only from enrolled and approved devices so that stolen credentials or session cookies are useless on an attacker's machine.
**Independent test:** demonstrable on its own via `quickstart.md` step 4.

### US4 — Enroll a new device (P0)
As an end user on a new device, I want to request enrollment and have it approved so that I can get back in without weakening the lock.
**Independent test:** demonstrable on its own via `quickstart.md` step 5.

## 3. Functional requirements
Format: `FR-id` — requirement `⇢ BRS reference`.

- **FR-SES-001** Server-side sessions in PostgreSQL with a Valkey cache. Created at authentication, rotated on privilege change, carrying `auth_time`, `amr`, `acr`. ⇢ §5.11 *(also ⇢ SEC-004)*
- **FR-SES-002** Organization policies: idle timeout, absolute lifetime, concurrent-session limit with strategy (`block|evict-oldest`), remember-me. ⇢ §5.11
- **FR-SES-003** List sessions (own, admin), device/browser parsed from User-Agent, approximate location from IP **only when a local offline GeoIP database file is configured by the operator** (no third-party lookup; Synvro bundles none), revoke one/all, logout everywhere. Revocation propagates to refresh tokens and back-channel logout. ⇢ §5.11, BR-013 *(also ⇢ PLT-009)*
- **FR-SES-013** An administrator holding `session.revoke_all` (organization owner, security administrator) can sign out everyone in their organization at once, with step-up and a reason: from then on no session, authorization code, refresh token or admin token of a person who signed in before is accepted, open sessions end with their token families and back-channel logouts, people can sign in again, machine clients' tokens are untouched, and one audit record is written. ⇢ G-44, owner request 2026-12-06
- **FR-SES-014** *(owner decision 2026-12-20; the job and its period are FR-FND-010 of module 000)* Sign-in sessions that ended or ran out are deleted after the retention period (30 days by default), never those of an organization under legal hold; the deleting role cannot touch a live session or read a token hash. ⇢ FR-FND-010
- **FR-SES-004** Unusual-session flag (new device fingerprint hash + IP network + UA) and new-login notification. ⇢ §5.11
- **FR-SES-005** Device registration uses a server-issued enrollment challenge, a device public key and a proof-of-possession signature; a client-generated identifier alone is never accepted as proof of a device. Registrations follow the **Device registration** state machine (`Pending → Approved ⇄ Suspended → Revoked`; `Pending → Rejected | Expired`). ⇢ §5.11, A-15
- **FR-SES-006** Device lock policy: `mode` is `off` (default), `monitor` or `enforce`, set per organization and tightenable (never loosenable) per unit, group, application and user; the policy also holds `approval_mode` (`admin` default, `existing-device` or `enrollment-code`) and `max_devices_per_user` (default 3 **(proposed)**). Switching to `enforce` needs step-up and a reason, is audited, and is refused if it would leave the acting administrator without an `Approved` device (self-lockout guard). ⇢ A-15
- **FR-SES-007** Where the effective policy is `enforce`, no session, SSO continuation, authorization code or token is issued unless the request carries valid proof of possession from an `Approved` device registered to that same user; otherwise the outcome is a generic `device_not_authorized` and no session exists. The check runs after primary credentials and MFA (so it reveals nothing about accounts), applies to password, federated and refresh paths, and returns `login_required` for `prompt=none`. It fails closed: if device state cannot be determined, access is denied. ⇢ A-15, AB-23
- **FR-SES-008** Sessions and refresh-token families record the `device_id` they were issued to. Every token issuance and refresh re-checks the device state, and suspending or revoking a device revokes its sessions and refresh-token families immediately and publishes `session.revoked`. ⇢ A-15, BR-013
- **FR-SES-009** A user on an unauthorized device who has fully authenticated may submit an enrollment request, which creates a `Pending` registration and no session. Approval follows `approval_mode`: an administrator holding `device.approve`; an already `Approved` device of the same user proving possession (a device can never approve itself); or a single-use enrollment code issued by an administrator, bound to the user, stored hashed and expiring after 24 h **(proposed)**. Pending registrations expire after 72 h **(proposed)**, and the user and eligible approvers are notified. ⇢ A-15, AB-24
- **FR-SES-010** Administrators holding `device.read`, `device.approve` or `device.revoke` can list, approve, reject, suspend, reinstate and revoke a user's devices. Users can list and revoke their own devices. Enrolling beyond `max_devices_per_user` is refused, and revoking a user's last `Approved` device under `enforce` warns first; recovery then needs an administrator-issued enrollment code. ⇢ A-15
- **FR-SES-011** In `monitor` mode access is allowed but every would-be denial is recorded as `device.access_denied` with `enforced=false`, and a report lists users with no `Approved` device. An organization owner or security administrator can switch `enforce` to `monitor` or `off` (step-up, audited), which takes effect for new requests immediately. ⇢ A-15
- **FR-SES-012** Every policy change, device transition, enrollment code issue or use, and denial is audited with ids only; public keys, labels and enrollment codes never appear in logs or events, and deleting a user deletes the user's device registrations (ADR-018). ⇢ A-15, SEC-003

## 4. Acceptance scenarios (Given / When / Then)
Every FR is referenced by at least one scenario (enforced by `scripts/check-spec-completeness.ps1`). Each becomes an automated test, tagged with its FR id, before implementation (Constitution VI).

- AS-SES-01 [FR-SES-001] Given a login, when a session is created, then it stores auth_time, amr, acr, and the session id changes at privilege change (no fixation).
- AS-SES-02 [FR-SES-002] Given idle timeout 30 min and absolute 8 h, when idle for 31 min on any instance, then the session is expired; at 8 h it ends regardless of activity.
- AS-SES-03 [FR-SES-002] Given a concurrent limit of 1 with evict-oldest, when a second login occurs, then the first session is revoked; with block, then the second login is refused.
- AS-SES-04 [FR-SES-003] Given a revoked session, when its refresh token or SSO cookie is used, then refused, back-channel logout is sent, and the session cannot be restored without new authentication (BR-013).
- AS-SES-05 [FR-SES-003] Given no offline GeoIP database configured, when listing sessions, then no location is shown and no third-party lookup occurs.
- AS-SES-06 [FR-SES-004] Given a login from a new device fingerprint hash and network, when it succeeds, then the session is flagged unusual and the user receives a notification.
- AS-SES-07 [FR-SES-005] Given a client-generated device id with no server enrollment proof, when used to claim a trusted device, then refused; an enrolled device must prove possession of its registered key.

- AS-SES-08 [FR-SES-006] Given device lock `off`, when an administrator sets `enforce` without step-up or reason, then it is refused; when the acting administrator has no `Approved` device, then it is refused; when set, then it is audited and a lower scope (unit, group, application or user) can tighten it but an attempt to set `off` below an organization that enforces is rejected.
- AS-SES-09 [FR-SES-007] Given `enforce`, when a user with valid credentials and MFA signs in from a browser with no `Approved` device, then no session, code or token is issued and the response is the generic `device_not_authorized`; from an `Approved` device with valid proof, then sign-in succeeds.
- AS-SES-10 [FR-SES-007] Given `enforce`, when a wrong password is used from an unauthorized device, then the response is the same generic failure as for any wrong password, and a replayed challenge, a signature from another user's device, or a session cookie presented without device proof is refused; with `prompt=none` and no proof, then `login_required`.
- AS-SES-11 [FR-SES-007] Given `enforce` and Valkey unavailable, when a user signs in from an `Approved` device, then device state is read from PostgreSQL and sign-in works; given PostgreSQL also unavailable, then access is denied.
- AS-SES-12 [FR-SES-008] Given a session and refresh-token family bound to an `Approved` device, when the device is suspended or revoked, then the session and family are revoked immediately, the next refresh fails, and `session.revoked` is published.
- AS-SES-13 [FR-SES-009] Given `enforce` and `approval_mode=admin`, when a fully authenticated user on a new device requests enrollment, then a `Pending` registration exists with no session, the user and approvers are notified, and after approval the same device can sign in; a device cannot approve itself, and an unapproved request becomes `Expired` after 72 h.
- AS-SES-14 [FR-SES-009] Given `approval_mode=enrollment-code`, when a code is used twice, after expiry, or by another user, then it is refused; the code is stored hashed and shown once.
- AS-SES-15 [FR-SES-010] Given a user with `max_devices_per_user` approved devices, when another enrollment is requested, then it is refused; a user can revoke their own device; an administrator without `device.approve` gets 403 and the denial is audited; revoking the last `Approved` device under `enforce` warns first.
- AS-SES-16 [FR-SES-011] Given `monitor`, when a user signs in from an unknown device, then access is allowed, `device.access_denied` is recorded with `enforced=false`, and the report lists the user; when an organization owner switches `enforce` to `monitor` (step-up), then new sign-ins succeed immediately.
- AS-SES-18 [FR-SES-002] Given an organization's `session.absoluteLifetimeMinutes` (720 when never chosen, never above the platform ceiling), when a user signs in, then the session ends that long after sign-in regardless of activity; when an administrator shortens the setting, then a session already open that is older than the new limit is refused on its next use; when the setting is lengthened, then no session already open lasts longer than it was given at sign-in; when the setting cannot be read, then no session is created or accepted. *(Owner decision 2026-11-26)*
- AS-SES-19 [FR-SES-002] Given a sign-in session past its absolute lifetime, when a code or refresh token issued under it (also with `offline_access`) is exchanged, then `invalid_grant` and no token is issued; a session that is only idle, or that a new sign-in in the same browser replaced, does not by this rule end its refresh tokens before its absolute lifetime. *(Owner decision 2026-11-26)*
- AS-SES-20 [FR-SES-002] Given a person's sign-in that is 8 hours old or older, when admin access is asked for, then it is refused: authorize with the `admin` scope asks for a new sign-in (`login_required` with `prompt=none`), a code or refresh token of an admin grant is not exchanged (`invalid_grant`), and the admin API answers 401 to the person's admin token. No admin access token issued for a person is valid past those 8 hours. The same sign-in session keeps serving requests without the `admin` scope for the organization's lifetime, and machine clients are not affected. *(Owner decision 2026-11-29)*
- AS-SES-21 [FR-SES-003] Given an administrator with `session.read`, when they list a user's sessions, then the user's live sessions of that organization are returned newest first, in pages, without any token or hash; a user of another organization is 404 and without the permission 403.
- AS-SES-22 [FR-SES-003] Given an administrator with `session.revoke` and step-up, when they end one session of a user, then it stops working, its refresh and access tokens end, back-channel logout is queued and the act is audited with them as actor; ending it again succeeds and ends any of its tokens still left; a session of another user or organization is 404; without the permission or step-up 403 and nothing changes.
- AS-SES-23 [FR-SES-003] Given the same administrator, when they end all sessions of a user, then every session and every token family of that user ends, `offline_access` included, other users are untouched, and the act is audited; the user can sign in again.
- AS-SES-24 [FR-SES-013] Given an organization with signed-in people, when an administrator with `session.revoke_all` and step-up signs everyone out with a reason, then every session, refresh token and admin token of those people stops working, other organizations and machine clients are untouched, people can sign in again, and one audit record exists (not one per session).
- AS-SES-25 [FR-SES-013] Given no permission, no step-up, no reason or another organization's route, when signing everyone out is asked, then 403, 403, 422 `session.reason_required`, 404, and nobody is signed out.
- AS-SES-26 [FR-SES-013] Given a session or token from before the sign-out that the sweep has not reached, when it is used, then it is refused (the gate), at the admin API and, since 2026-12-06, at introspection, `userinfo` and refresh too; running the sign-out again does no harm.
- AS-SES-27 [FR-SES-013] Given a caller acting on the platform who holds platform-owner now, when they sign out another organization with step-up and a reason (permission `session.revoke_tenant`), then it happens as AS-SES-24 for that organization, with its own issuer on the back-channel logouts, and the record goes into the platform trail and the organization's; the Platform Organization is refused (409); anyone else naming that organization is told it does not exist (404). The same sign-out runs when a platform owner revokes another organization's key with `signOutEveryone` (AS-KEY-12) and when an organization is suspended (AS-RLM-50).
- AS-SES-28 [FR-SES-013] Given a sign-out of everyone, when the request returns, then the gate is set, open sessions have ended and the logouts are queued; the Worker then revokes the token families of people's sessions and their tokens, never a machine client's nor another organization's, and a repeat finds nothing.
- AS-SES-29 [FR-SES-013] Given a sign-out that arrives while a sweep runs, or after one, when the Worker next runs, then the organization is swept again.
- AS-SES-30 [FR-SES-013] Given a failure while sweeping one organization, when the Worker runs, then it stays pending and is retried, and the others are swept.
- AS-SES-31 [FR-SES-013] Given two Worker instances, when both reach a pending sign-out, then only one sweeps at a time; the age of the oldest pending sign-out is reported (`synvro.sessions.signout_sweep.oldest_pending_age.seconds`).
- AS-SES-32 [FR-SES-014] Given live sessions, sessions that ended recently and long ago, and one of an organization under legal hold, when the retention job runs, then only those that ended before the period, outside the hold, are deleted; the retention role cannot delete a live session or read a token hash.
- AS-SES-17 [FR-SES-012] Given any device lifecycle transition or policy change, when it completes, then an audit event exists, no key material or enrollment code appears in logs or events, and deleting the user removes the device registrations.

## 5. Non-functional requirements
Applicable (see `docs/requirements/nfr-catalogue.md`): NFR-SEC-001, NFR-SEC-003, NFR-SEC-004, NFR-OBS-001, NFR-MAINT-001, NFR-SCAL-002.

## 6. Security and abuse cases
| Abuse case | Description | Primary controls |
|---|---|---|
| AB-06 | Refresh token theft and replay | Rotation, reuse detection revokes family and session, sender constraint optional (R2 DPoP) |
| AB-18 | Session fixation / CSRF on session endpoints | Session id rotation on auth, antiforgery, `SameSite`, origin checks |
| AB-23 | Stolen credentials, cookie or refresh token used from an unauthorized device | Device proof under `enforce`, device re-check on every refresh, fail closed (FR-SES-007/008) |
| AB-24 | Device enrollment abuse (self-approval, stolen approval or code, flooding) | No self-approval, single-use hashed codes with TTL, `max_devices_per_user`, notifications, audit (FR-SES-009/010) |

## 7. Edge cases and design notes
- A non-extractable browser key cannot be copied to another machine, but malware on the enrolled device can still use it; device lock reduces credential-theft risk, it does not make a compromised endpoint trustworthy. A stolen access token stays valid until it expires unless the resource uses reference tokens (ADR-005).
- Device flow (R1.1) under `enforce`: the browser where the user approves the code must itself be an `Approved` device.
- revoke → next token refresh fails, SSO cookie invalid, back-channel logout sent; concurrent limit evicts oldest; idle expiry honoured across instances.

## 8. Out of scope
- Hardware attestation of devices (Apple App Attest, Play Integrity, TPM), MDM/EDR compliance signals and DPoP sender-constrained access tokens: R2, as additional proof types behind the same gate (ADR-019).
- Device lock for machine clients (`client_credentials`): it applies to interactive user access only.
- Capabilities assigned to other modules, and R2/R3 items listed in `docs/requirements/release-roadmap.md`.

## 9. Open questions
- **Administrators' session control (2026-12-06, FR-SES-003):** ending a user's sessions needs step-up, as every other action that ends a user's access (owner decision 2026-11-25, spec 004 AS-USR-18). An administrator may end their own. `device`, `browser` and `unusual` are optional in the contract (owner: "decide from Keycloak/Casdoor"; neither requires them). **Open:** whether to store the client address and user agent of a session, as both products do (privacy decision).
- **Owner decisions, 2026-11-26** (FR-SES-002, absolute lifetime): a shortened lifetime applies at once to sessions already open (AS-SES-18); reaching it also ends code and refresh token exchanges, `offline_access` included (AS-SES-19).
- **Owner decision, 2026-11-29** (security baseline "admin sessions ≤ 8 h absolute", AS-SES-20): the limit applies to **admin access**, not to the whole sign-in session, counted from the sign-in (`auth_time`). It is fixed at 8 hours; a shorter organization lifetime applies first.
- **Decided 2026-12-22 (owner: "decide for me"), concurrent-session limit (FR-SES-002, AS-SES-03):** settings `session.maxConcurrentSessions` (1 to 100; absent = unlimited) and `session.concurrentSessionStrategy` (`evict-oldest` by default, or `block`). Per person and organization, over live sessions; the oldest by creation goes first, with its tokens (back-channel logout sent as for any revoked session); `block` refuses after the password and second step, never before, so it tells nothing to someone without the password. Not built: Console fields, a notice mail, an audit record per eviction.
- **Decided 2026-12-22 (owner: "choose for me the best decision"), evicted sessions:** the audit record has its own action, `session.evict_concurrent` (actor system, target the session, same transaction as the revocation), so an auditor can tell a limit from an incident revocation (`session.revoke`). **The person is not notified**: Keycloak and Casdoor do not either, a mail on every eviction is noise for a person who simply signed in elsewhere, and a person who did not sign in is told by the new-sign-in notice, not by this one. Reopen if a notice for new sign-ins from unknown browsers is specified.
- **Decided 2026-12-22 (owner: "decide for me"), floor for the lifetime:** the API accepts an absolute lifetime of at least 5 minutes (the same floor as the idle timeout); a value stored earlier below that is still read as it is, and only a new save is refused. Found 2026-11-26: the smallest lifetime was 1 minute, so an administrator could make signing in almost useless, their own included. Should reaching the lifetime send back-channel logout? **Decided 2026-12-22 (owner: "decide for me", by the rule to follow Keycloak and Casdoor): no.** Neither sends a logout token when an SSO session merely expires; both send it for an explicit logout, a revocation or an administrator's action. An application learns of the end from its tokens: the access token ends with the session (AS-SES-18), and since 2026-12-22 a refresh token past the lifetime is refused and introspects as inactive (AS-SES-19). Back-channel logout stays tied to ending a session on purpose (AS-SES-04, FR-SES-013, reuse of a refresh token, account deletion). Idle expiry is the same. (The question about a floor for the lifetime is still open.)
- **Reversed 2026-12-26 (review of the delegated decisions): an administrator may not approve a device of their own.** Another administrator must approve it (`device.self_approval`, refused; rejecting one's own request is still allowed). A recovery without a second administrator is an operator act in the runbook, not an approval. Earlier reading, superseded:  "a device can never approve itself" (FR-SES-009, AB-24) is about approval *by a device*. An administrator holding `device.approve` may approve a registration of their own, with step-up, and the audit record shows them as both. Refusing it would leave an organization with one administrator unable to approve their first device, which the self-lockout guard of FR-SES-006 requires; under `enforce` an unapproved device gets no session, so it cannot be used to approve itself.
- **As built 2026-12-26 (device lock, organization scope), to be confirmed or changed:** a signature must come within 60 s of the page being shown, but the completed authentication waits 5 minutes for it, so that a person can name a new device without typing the password again. An access token issued before `enforce` lasts until it expires (ADR-019's limit); sessions, SSO, code and refresh exchanges and the account API stop at once. In `monitor` a person on an unknown browser sees the registration page and may continue without registering. `approvalMode` other than `admin` is refused until built. The self-lockout guard counts a platform administrator as a person and refuses a machine client.
- **Decided 2026-12-26 (owner: "decide the best decision for me"; reopen if wrong), approval from an existing device (FR-SES-009, `approval_mode=existing-device`):** (1) a person asks for an approver's challenge with a new account call `POST /account/v1/devices/challenges` (60 s, single use, for the person and purpose `approve`, answered with `challengeId`, `nonce` and `expiresAt`); (2) the approving browser signs, with its Approved key, the message `synvro-device-proof-v1`, `approve`, the issuer, the person, the challenge id, the nonce and the **target device id**, one per line, so a signature approves one device only; (3) the approver must be an Approved device of the same person and not the target, which the existing `approveFromMyDevice` contract already names (`ApproveWithProof`); (4) administrators keep `device.approve` in every mode (the recovery path), and enrollment codes still approve in every mode; (5) the person is not mailed when a device waits (notices stay open). Contract: one additive path, to be recorded in `docs/architecture/api/contract-changes.md` when built. Not yet built.
- **Confirmed by the owner 2026-12-26 and built:** approval from an existing device applies **only** under `approval_mode=existing-device`, which can now be chosen; the default stays `admin`. Found while building the screen: the API approved in every mode, against "Approval follows `approval_mode`" (FR-SES-009); it now answers `device.approval_mode_forbidden` in the other modes, also for a challenge handed out before the policy changed.
- **As built 2026-12-26 (notices of a waiting device, FR-SES-009, AS-SES-13; replaces point 5 of the decision above), to be confirmed or changed:** the person and the approvers are mailed when a registration is left waiting (not when a code approves it). "Eligible approvers" are read as for security events (FR-AUD-005): the security administrators, or the owners when nobody holds that role; other holders of `device.approve`, unit administrators among them, are not mailed. The requester is not mailed as an approver. No link, id or device name; at most one mail per recipient in a clock hour; a user without a verified address gets none; the security-alert template, English text.
- **Open:** if every administrator loses their device under `enforce`, only a database change brings them back (runbook section C) unless an enrollment code was issued to one of them beforehand. Break-glass (FR-PLT-007) does not change this: it is access to user data, not a way to change the policy. **[NEEDS CLARIFICATION]:** should the platform be able to return an organization to `monitor`, and under whose approval?
- GeoIP: optional and operator-supplied. Synvro reads a configured MMDB-format file (a permissively licensed reader library is verified at version lock); no database is bundled or redistributed. DB-IP Lite (attribution licence) or MaxMind GeoLite2 (the operator accepts its terms) are examples *(decided by owner delegation 2026-11-20)*.
## 10. BRS coverage
| FR | BRS reference |
|---|---|
| FR-SES-001 | §5.11; SEC-004 |
| FR-SES-002 | §5.11 |
| FR-SES-003 | §5.11, BR-013; PLT-009 |
| FR-SES-004 | §5.11 |
| FR-SES-005 | §5.11; A-15 |
| FR-SES-006 | A-15 |
| FR-SES-007 | A-15; AB-23 |
| FR-SES-008 | A-15; BR-013 |
| FR-SES-009 | A-15; AB-24 |
| FR-SES-010 | A-15 |
| FR-SES-011 | A-15 |
| FR-SES-012 | A-15; SEC-003 |
