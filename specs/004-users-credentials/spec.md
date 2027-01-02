# Feature Specification: Users and credentials

**Spec ID**: `004-users-credentials`  
**Release**: R1  
**Status**: Accepted, implementation-ready  
**BRS sources**: §5.3, USR-001..018, SEC-002/003/013, BR-012, BR-024, AC-010, AC-011  
**Depends on**: 001, 003  
**Last updated**: 2026-11-20

> Behaviour and constraints only; implementation lives in `plan.md`. Terms follow `docs/requirements/glossary.md`; state names follow `docs/architecture/state-machines.md`.

## 1. Purpose and boundary
User lifecycle and status machine, profile and attributes, password credentials and policy, lockout, registration, email/phone verification, recovery, import/export, deletion and anonymisation.

- **Owns:** users
- **Does not own:** anything assigned to another module in `docs/architecture/modules-and-boundaries.md`.

## 2. User stories
### US1 — Self-registration with verification (P0)
As a visitor, I want to register and verify my email so that I can use applications of this organization.
**Independent test:** demonstrable on its own via `quickstart.md` step 1.

### US2 — Password reset (P0)
As a user, I want to reset a forgotten password via email so that I can regain access securely.
**Independent test:** demonstrable on its own via `quickstart.md` step 2.

### US3 — Admin manages users (P0)
As an organization administrator, I want to create, search, suspend and delete users so that I control who has access.
**Independent test:** demonstrable on its own via `quickstart.md` step 3.

### US4 — Bulk import (P1)
As an organization administrator, I want to import users from CSV/JSON so that migration from another system is possible.
**Independent test:** demonstrable on its own via `quickstart.md`.

## 3. Functional requirements
Format: `FR-id` — requirement `⇢ BRS reference`.

- **FR-USR-001** CRUD, search (prefix, email, status, attribute filters, cursor paging), activate/deactivate/suspend/archive/delete/restore per F3 state machine, optimistic concurrency. ⇢ USR-002/009/012/013, §5.3 *(also ⇢ BR-001)*
- **FR-USR-002** Self-registration when organization policy allows. Flow: validate → create `Pending` → send verification (single-use, 24 h, hashed token) → on verify, `Active` or `PendingApproval` per policy. Resending is rate-limited. ⇢ USR-001/004/018, §10.3
- **FR-USR-003** Password policy (F7), change (requires current password or recent auth), reset via emailed single-use token (1 h, hashed, invalidated by password change), history, optional expiry, `must_change`. Reset revokes all sessions and refresh tokens (configurable). The breached-password list is supplied by the operator (Synvro bundles none): the platform loads a local list file; when none is loaded the breached check is skipped with an operator warning while length, username and history rules still apply. ⇢ USR-006/007, SEC-002/003
- **FR-USR-004** Lockout and unlock (automatic expiry or admin unlock). *(architect decision, 2026-11-25, delegated by the owner)* Completing a password reset also ends the current password lockout, because it proves control of the verified mailbox; it changes nothing about a second factor or its lockout. This gives a locked-out person a way back in; it does not stop someone locking the account again (a limit by request source, ADR-009, is still to be built). *(owner decision, 2026-11-27)* The user is told by email when a temporary sign-in lock starts: the account's password lock, a known browser's password lock or the second step's lock, at most one email per user and type in 24 hours (section 9). ⇢ USR-008, SEC-013 *(also ⇢ BR-012)*
- **FR-USR-005** Profile and custom attributes: organization-defined attribute schema (type, required, validation, visibility `user-editable|admin-only`), included in tokens only via explicit claim mappers. ⇢ USR-003/011/014
- **FR-USR-006** Email/phone change requires verification of the new value, notifies the old, keeps old valid until confirmed. ⇢ §5.3 *(also ⇢ USR-005)*
- **FR-USR-007** Import (CSV/JSON, up to 10 k rows per job, async, dry-run, per-row error report, password hash import for Argon2/PBKDF2/bcrypt with rehash on login) and export (authorized, audited, async). ⇢ USR-010, BR-024
- **FR-USR-008** Bulk operations (suspend, delete, assign role/group) with per-item result. ⇢ USR-017
- **FR-USR-009** Account deletion: self-request → grace 14 d **(proposed)** → anonymize (PII removed, tombstone retained) → emit `user.deleted`. Data-subject export of personal data. ⇢ USR-013, §8.3, F-10
- **FR-USR-010** Account activity history (own and admin view). ⇢ USR-015

**Minimum password length (architect decision, 2026-11-26, delegated by the owner; part of FR-USR-003).**
- The minimum in force is the highest of: 12 (security baseline), the platform's configured minimum, and the organization's `settings.password.minLength`. An organization can make the rule stricter, never weaker. The maximum stays 128.
- It applies whenever a password is chosen: user creation with an initial password, invitation acceptance, password reset and self-registration. First-run setup applies the platform minimum, because the Platform Organization has no settings yet. Passwords already set keep working and are not re-checked at sign-in.
- A refused password does not spend an invitation, reset or verification link, and the page that asks for a password states the minimum in force.
- An organization whose setting cannot be read refuses the change (fails closed).

**Breached-password check (owner decisions, 2026-11-28; part of FR-USR-003).**
- *List:* a local file in the Pwned Passwords "ordered by hash" text format: one entry per line, the SHA-1 of the password's UTF-8 bytes as 40 hexadecimal digits, optionally followed by `:` and a number, the lines in ascending order of the hash. It is searched in place. Every listed password is refused, whatever its number.
- *When:* wherever a password is chosen: first-run setup, user creation with an initial password, invitation acceptance, password reset and self-registration. Passwords already set are not re-checked at sign-in. A refused password spends no link.
- *Fail closed:* with a list configured that is missing, unreadable or not in this format, the web host does not start. If the check cannot be made later, the password is refused; sign-in is not affected. The check is never silently off.
- *No list:* the check is skipped and the operator is warned **internally only**: a warning in the log at start, and a value on the internal metrics port with an alert rule. This is the "health view" of AS-USR-17: `/health/ready` is readable without signing in and says nothing about the list.
- *Implementation choices, not owner decisions:* the setting is `Passwords:BreachedListPath`, read by the web host at start (restart to change the list). At start a file of up to 64 MiB is read whole; of a larger one the first, the last and 1,000 lines spread over it are checked, and the web host then reads the whole file in the background (2026-12-19, AS-USR-53). A fault found there refuses every new password until the file is repaired and the host restarted; until that read ends, a fault the sample missed is noticed only if a lookup meets it, so a listed password may be accepted. The password is compared exactly as typed.

**Password history and the organization-name rule (owner decisions, 2026-11-28; part of FR-USR-003, security baseline "Password policy").**
- *History:* a new password may not be one of the user's **last 5, the current one included**. An organization may raise the number with `settings.password.historyCount`, up to **24**, never below 5.
- *Where:* at password reset, the only way to replace a password today. The other paths set an account's first password. A change by the user, when built, must apply it too.
- *Organization name:* a password may not contain the organization's **slug**, or its **display name as a whole**, as written or without spaces, in any letter case. Single words of a name are allowed ("Acme Bank" refuses `acmebank`, not `bank`). It applies wherever a password is chosen. At first-run setup the names are `platform` and the configured name of the Platform Organization.
- A refused password spends no link and changes nothing. Passwords already set keep working.
- *Implementation choices, not owner decisions:* a form shorter than 4 characters is not checked, as for usernames. Only the hashes the number in force needs are kept (at most one fewer than it), trimmed at each change: after an organization raises the number, the longer history builds up from then on. Passwords replaced before this was built are not known. The history is compared last, after the other rules, because each entry costs a hash. A holder of a valid reset link learns whether a password they try was used recently.

**Password change, forced change and expiry (owner accepted 2026-12-01; rest of FR-USR-003; `proposal-password-change.md`). Built (T-PWC1 to T-PWC6); the stack check is open, see `tasks.md`.**

**Change by the user.**
- A signed-in, `Active` user replaces their password by giving the current one and a new one. A user with an authenticator needs a session (for the API: a token) that passed the second step.
- The new password must meet every rule in force: minimum length, username, address and organization name, the breached list, and history (which includes the current password). A refused password changes nothing.
- A wrong current password counts as a failed sign-in: on the known browser's count when the page is used from a known browser, otherwise on the account's. While that count is locked, a change is refused even with the right password, with the same answer as a wrong one. The lock and its email work as at sign-in.
- A change that succeeds, in one transaction: stores the password, ends reset links, forgets the account's known browsers, clears `must_change`, writes the audit record `user.password.change` and records the event from which the security email is sent. Every other session and **all** refresh tokens are ended **before** that transaction and **again after it** *(owner, 2026-12-01; this replaces the accepted draft, which wrongly put them in the same transaction: they belong to other modules)*. If saving fails, the user is only signed out elsewhere. If the host stops between saving and the second pass, only something started with the old password in that gap survives. On the page, the session that made the change gets a new cookie value and stays; its refresh tokens end like all others. Through the API, the session behind the token stays. Access tokens already issued work until they expire.
- No audit record, event, log or email holds either password.

**Forced change (`must_change`).**
- A password is marked when (a) an administrator sets it as the initial password at user creation, or (b) an administrator uses the new operation `POST /admin/v1/organizations/{organizationId}/users/{userId}:require-password-change`. Passwords the user chooses (first-run setup, invitation, self-registration, reset, change) are never marked, and clear the mark.
- The operation needs the new permission `user.require_password_change` and step-up. It marks the password and stores the audit record `user.password.require_change` with the mark in one transaction, and ends all of the user's sessions and refresh tokens before and again after it, as for a change *(owner, 2026-12-01)*. It answers 204, also when the mark is already there (sessions are ended again). A user with no password: 409 `user.no_password`. An administrator may use it on their own account.
- A marked user signs in as usual (password, then the second step or the forced enrolment) and then **must choose a new password before any session or code exists**. The step does not ask for the current password again. The same password rules apply.
- *(owner, 2026-12-01)* A password chosen at that step sends the security email, as other password changes do; the text does not say that sessions were ended. The step ends no session: after an administrator's request they ended already, and expiry affects none (AS-USR-43). It stores the same audit record, `user.password.change`.

**Optional expiry.**
- `settings.password.expiryDays`: a whole number from 30 to 365; absent means off, the default. The Console's settings screen offers it. The Platform Organization has no settings, so its passwords do not expire. *(Implementation, 2026-12-01: its settings can in fact be saved, so there the setting is refused with `settings.not_supported`, ignored if stored anyway, and not offered by the Console. This keeps both this sentence and the rule that nothing unenforced is stored.)*
- A password older than the number in force, counted from when it was last set, is treated at the **next password sign-in** like a marked one. Open sessions, refresh tokens and authorization requests that use them are not affected. Turning expiry on or shortening it applies to existing passwords at once.
- If the setting cannot be read or is not valid, a password sign-in is refused (fails closed), as for other settings.
- **Fix needed:** converting a stored hash at sign-in must no longer update `changed_at`. Accounts already converted carry the conversion date, so they expire later than their real age says.

**Account API.**
- `/account/v1/password:change` accepts only a user's access token that has the `account` scope, was issued to that organization's Account Portal client, and belongs to the organization of the host. No other client gets the scope in a user sign-in, and no service client gets it at all. A token of an ended session is refused. The user is always the token's subject; nothing in the body names a user or organization.
- Existing Account Portal clients get the scope by migration.
- **No product client can call it yet:** the portal's BFF does not exist. It is proved by tests and by the stack check, which reads the client secret with the development root token.
- *Limits chosen with it:* a forced change sends no email of its own; no warning comes before expiry; initial passwords set before this was built are not marked; the admin API's user shows `mustChangePassword`, not expiry. New permission `user.require_password_change`: `organization-owner`, `organization-admin`, `security-admin`. Wrong current passwords: 10 a minute and 30 in 10 minutes, per organization and address on the page and per organization and user on the API.

**Self-registration (architect decision, 2026-11-25; part of FR-USR-002).**
- *Policy:* `settings.registration.selfRegistration` (boolean, default `false`). It is never in effect for the Platform Organization, where the administrators live. When it is off, the registration pages do not exist (404) and a link already sent no longer works.
- *Form* (`/auth/register`, module 009): email address and an optional display name. **No password is asked**: someone who types another person's address could otherwise choose the password that person's account gets when they confirm it.
- *Username:* the normalised email address. A freely chosen username could not be refused without telling a stranger which usernames exist.
- *Uniform answer:* the same page and status whatever exists, and the work runs after the answer, so neither tells an address apart (AB-09). A new address gets a `Pending` user and a verification email. An address that is verified, or belongs to a user an administrator created, changes nothing and sends nothing. An address with an unfinished self-registration gets a new link, which ends the earlier one. At most 3 verification emails per account per hour.
- *Verification* (`/auth/verify-email`): a 32 byte single-use token, only its SHA-256 stored, valid 24 hours, bound to the address, linked on the organization's own host. Opening the page changes nothing (mail scanners open links). The password policy is checked before the token is used; success sets the password, marks the address verified, makes the user `Active` and ends other links. Every problem with a link gives one generic page.
- *Audit:* `user.register` and `user.register.verify`, written with the change, without address, token or password.

**Invitations (owner decision, 2026-11-24; part of FR-USR-001 and FR-USR-002).** An administrator invites a `Pending` user who has an email address.
- *Resource:* `POST|DELETE|GET /admin/v1/organizations/{org}/users/{userId}/invitation`. POST issues the invitation or sends it again (the earlier one is ended; an expired one can be sent again); DELETE revokes the open one and is idempotent; GET returns the newest invitation's lifecycle status `pending`, `expired`, `accepted` or `revoked`, never the token. POST honours `Idempotency-Key`.
- *Permission:* `user.invite` (organization-owner, organization-admin, security-admin); nothing implies it, not even `user.create`. Reading the status needs `user.read`.
- *Lifetime:* the organization chooses 1 to 7 days (`settings.registration.invitationLifetimeDays`), default 7. The expiry is fixed when the invitation is issued, so changing the setting never changes invitations already sent. Timestamps are UTC.
- *Token:* 32 random bytes, single use, only its SHA-256 stored, bound to the invited address (compared normalized). Changing the user's address ends the invitation; a new one is needed. The link is built on the organization's own canonical host, never on a request header.
- *Acceptance* (`/auth/accept-invitation`, module 009): the password policy is checked before the token is used; success sets the password, marks the invited address verified, makes the user `Active` and ends other invitations.
- *`sendInvitation: true` at user creation:* the user is created first, then the same invitation service is used as a separate step. A failure to issue or to queue never undoes the user; the response says whether the invitation was issued and queued, and the administrator can retry through the resource. Queued is never reported as delivered.
- *Separate lifecycles:* the invitation's status (above) and the delivery of its email (module 003, `GET .../notifications/deliveries`) are independent: a dead-lettered email leaves the invitation `pending`.

## 4. Acceptance scenarios (Given / When / Then)
Every FR is referenced by at least one scenario (enforced by `scripts/check-spec-completeness.ps1`). Each becomes an automated test, tagged with its FR id, before implementation (Constitution VI).

- AS-USR-01 [FR-USR-001] Given 1 M users in an organization, when listing with email prefix filter and cursor paging, then p95 < 500 ms and results are organization-scoped.
- AS-USR-02 [FR-USR-001] Given a stale row_version on PATCH, when applied, then 409; given an invalid status transition (Deleted→Active), then 422.
- AS-USR-03 [FR-USR-002] Given registration enabled, when a visitor registers and verifies within 24 h, then the account becomes Active (or Pending-approval per policy).
- AS-USR-55 [FR-USR-002] Given registration that needs approval, when a registration is confirmed and waits, then the security administrators, or the owners when nobody holds that role, are mailed without the registrant's name, address or a link, at most once per recipient in a clock hour.
- AS-USR-04 [FR-USR-002] Given a used or expired verification token, when presented, then rejected with a uniform error and nothing changes.
- AS-USR-05 [FR-USR-002] Given the same email registered in organization A and organization B, when both register, then both succeed; given a duplicate verified email in one organization, then rejected.
- AS-USR-06 [FR-USR-003] Given a password on the breached list, shorter than 12 chars, or equal to the username, when set, then rejected with policy reasons.
- AS-USR-07 [FR-USR-003] Given a reset for an unknown email, when requested, then the response and timing equal those for a known email and no email is sent.
- AS-USR-08 [FR-USR-003] Given a successful reset, when completed, then the token is single-use, all sessions and refresh tokens are revoked per policy, and a notification is sent.
- AS-USR-09 [FR-USR-004] Given 5 failures in 15 min, when the 6th login is attempted, then the account is Locked for 15 min (doubling to 24 h) and the correct password is also refused while locked; an admin unlock restores access. *(Since 2026-11-27 for browsers that are not known for the account; see AS-USR-24 to 26.)*
- AS-USR-21 [FR-USR-002] Given registration off (the default) or the Platform Organization, when the registration pages are asked for, then 404; given it is switched off after a link was sent, then the link is refused and nothing changes.
- AS-USR-22 [FR-USR-002] Given an address that is verified, belongs to an administrator-created user, or already has an unfinished registration, when it registers, then the answer is the same as for a new address; only the unfinished registration gets a new link, the earlier link is dead, and a fourth request within an hour sends nothing.
- AS-USR-23 [FR-USR-003] Given an organization whose minimum password length is 16, when a shorter password is chosen at user creation, invitation acceptance, password reset or self-registration, then it is refused with `user.password_too_short`, the link is not spent and the page states 16; one of 16 characters is accepted. Given a stored value below 12 or no value, then 12 applies.
- AS-USR-20 [FR-USR-004] Given an account locked by wrong passwords, when its holder completes a password reset, then the new password signs in at once and the authenticator is still required; a refused reset (weak password, bad or used token) leaves the lock in place.
- AS-USR-24 [FR-USR-004] Given a browser that completed a sign-in to an account within the last 90 days, when wrong passwords from other browsers have locked the account, then the right password in that browser still signs in (a second factor is still asked for), and the lock for other browsers stays.
- AS-USR-25 [FR-USR-004] Given a known browser, when 5 passwords in a row from it are wrong, then it is locked as an account is (15 min, doubling to 24 h), the right password included, and gets no further try through the account; its failures do not count against the account, and other browsers are unaffected. A browser known for one account is unknown for every other.
- AS-USR-26 [FR-USR-004] Given a known browser, when the account's password is reset, or 90 days pass without a completed sign-in in it, then it is an ordinary browser again; an administrator's unlock ends the account's lock and every browser's lock.
- AS-USR-27 [FR-USR-004] Given a user with a verified email, when the account's password lock, a known browser's password lock or the second step's lock starts, then they are sent an email that says which sign-in is locked, when the lock started and what to do, without a network address or a link; the second step's email says that someone has their password or an open session of theirs. A wrong password or code that starts no lock sends nothing.
- AS-USR-28 [FR-USR-004] Given a user was sent a lockout email, when a lock of the same type starts within 24 hours, then no further email is sent; a lock of another type is still told, and so is one of the same type 24 hours or more later. Handling the same lock again queues one email, also after a failed first attempt.
- AS-USR-29 [FR-USR-004] Given a user without a verified email, when a lock starts, then nothing is sent and the lock works as before. An organization has no setting that turns lockout emails off.
- AS-USR-30 [FR-USR-003] Given a loaded list, when a password on it is chosen at first-run setup, user creation, invitation acceptance, password reset or self-registration, then it is refused with `user.password_breached`, nothing changes and no link is spent; a password that is not on the list is accepted.
- AS-USR-31 [FR-USR-003] Given a configured list that is missing, unreadable, empty, not in the format or not in ascending order, when the web host starts, then it does not start and the message names the setting without quoting the file. Given a list that cannot be searched later, when a password is chosen, then it is refused with `user.password_check_unavailable`, nothing changes, no link is spent, and signing in still works.
- AS-USR-32 [FR-USR-003] Given no configured list, when the web host runs, then it logs a warning at start and reports on its internal metrics port that no list is loaded, an alert rule fires on that value, and `/health/ready` does not mention the list.
- AS-USR-53 [FR-USR-003] Given a list too large to be read at start with a fault the sampled lines do not show, when the full check after the start reaches it, then from then on every new password is refused with `user.password_check_unavailable`, the fault is logged without quoting the file, a failed check is counted and the list is no longer reported as loaded; a sound file stays in use, and stopping the host during the check reports no fault.
- AS-USR-33 [FR-USR-003] Given a user who has had several passwords, when a reset chooses any of the last 5, the current one included (or of the number up to 24 the organization sets), then it is refused with `user.password_reused`, nothing changes and the link is not spent; an older one is accepted. Given `settings.password.historyCount` below 5 or above 24, when saved, then it is refused.
- AS-USR-34 [FR-USR-003] Given a password that contains the organization's slug, or its whole name with or without spaces, in any letter case, when chosen at first-run setup, user creation, invitation acceptance, password reset or self-registration, then it is refused with `user.password_contains_organization_name` and no link is spent; one that contains only a single word of the name is accepted.
- AS-USR-35 [FR-USR-003] Given a signed-in user, when they give the right current password and a new one that meets the rules, then the new one signs in and the old one does not; other sessions and every refresh token are ended; the page's session continues under a new cookie value; reset links and known browsers are gone; one `user.password.change` record exists and one security email is queued.
- AS-USR-36 [FR-USR-003] Given a new password that breaks a rule, is breached, or is one of the recent ones, when submitted, then it is refused with that rule's code and nothing changes, no session ends and no email is sent.
- AS-USR-37 [FR-USR-003] Given a signed-in user, when 5 wrong current passwords are given in a row, then the sign-in lock starts as at sign-in and its email is sent; while it lasts the right current password is refused with the same answer; the page and the API are also rate limited.
- AS-USR-38 [FR-USR-003] Given a user with an authenticator, when the session or token did not pass the second step, then the change is refused and nothing changes. Given a forged or missing anti-forgery value, no session, or another organization's host, then the page changes nothing.
- AS-USR-39 [FR-USR-003] Given an initial password set by an administrator, when the user signs in with it, then no session or code exists until they choose a new password that meets the rules; afterwards the sign-in completes and the next one does not ask again.
- AS-USR-40 [FR-USR-003] Given a marked user with an authenticator, when they sign in, then the second step comes before the new password, and neither the password alone nor the change step skips it. The change step's state is single use, lasts 5 minutes, works only on its host and browser, and is void if the password or the account's status changed meanwhile.
- AS-USR-41 [FR-USR-003] Given an administrator with step-up and the permission, when they require a change, then the user's sessions and refresh tokens end, the next sign-in asks for a new password, and the audit record exists; without step-up 403 `auth.step_up_required`, without the permission 403, for another organization's user 404, for a user without a password 409 `user.no_password`, and nothing changes.
- AS-USR-42 [FR-USR-003] Given a marked password, when the user completes a password reset instead, then the mark is gone. Passwords chosen at first-run setup, invitation acceptance and self-registration are not marked.
- AS-USR-43 [FR-USR-003] Given expiry of 90 days, when a user signs in with a password set 91 days ago, then they must choose a new one; with one set 89 days ago they sign in. Open sessions and refresh token exchanges of the first user continue. With no setting, no password expires.
- AS-USR-44 [FR-USR-003] Given `expiryDays` of 29, 366, a fraction or text, when saved or imported, then 422. Given a stored value that is not valid, then password sign-ins are refused.
- AS-USR-45 [FR-USR-003] Given a password whose stored hash is due for conversion, when its user signs in and it is converted, then the time it was last set does not change.
- AS-USR-46 [FR-USR-003] Given the account API, when the call carries a user token of the Account Portal client with the `account` scope, then a change works as on the page (the session behind the token stays); a token without the scope, of another client, of a service client, of another organization or of an ended session is refused and nothing changes.
- AS-USR-47 [FR-USR-009] Given a signed-in user, when they request deletion with `confirm: true`, their current password and, with an authenticator, a code, then 202 with `requestedAt` and `scheduledFor` 14 days later, their other sessions and tokens end, a mail says when and how to cancel, and the request is audited; a repeat keeps the first date. A missing or wrong password is 422 `user.current_password_wrong` (counted by the lockout), a missing or wrong code 422 `mfa.code_invalid`, `confirm` not true 422 `validation.failed`, and nothing is stored.
- AS-USR-48 [FR-USR-009] Given a pending request, when the user reads it, then the dates are returned; when they cancel, then nothing will be removed and the cancellation is audited; without a request reading is 404 `user.deletion_not_requested` and cancelling is 204.
- AS-USR-49 [FR-USR-009] Given the only organization owner who can sign in, or anyone holding a platform administrator role, when they request deletion, then 409 (`owner.last_owner`, `account.platform_admin`) and nothing is stored.
- AS-USR-50 [FR-USR-009] Given a request whose date has passed, when the Worker runs, then that user's personal data is removed as in point 6 of the proposal, the status is `Deleted`, `user.deleted` is published and audited, and no other user is changed. It waits while the organization is under legal hold, and while the user is the only owner; a cancelled or not yet due request changes nothing.
- AS-USR-54 [FR-USR-009, FR-AUT-004] Given a session that is still alive on the day of deletion, at an application with a back-channel logout address, when the Worker removes the person, then it records the session and application by id (it has no signing key), the web host signs the logout token and queues it for delivery within a run or two, and each is sent once. Deletion does not wait for the web host. *(Design of 2026-12-19 for gap G-46: the Worker gets no signing key.)*
- AS-USR-52 [FR-USR-002] Given a user who registered themselves and never confirmed the address, when 7 days have passed since their last link ended, then the account is emptied as in account deletion (status `Deleted`, address and username free, links removed) and `user.register.expire` is audited without the address; given a link still inside the 7 days, a user created or invited by an administrator, a verified address, or an organization under legal hold, then nothing changes.
- AS-USR-51 [FR-USR-009] Given a signed-in user, when they ask for an export, then 202 with a `jobId`; downloading it returns their profile, addresses, authenticator status, roles, sessions, consents and own audit events and no password hash, secret, token or code; another user, or a download after 24 hours, is 404 `user.export_not_found`; a sixth request in a day is 429; each request and download is audited.
- AS-USR-10 [FR-USR-005] Given an admin-only attribute, when the user edits their profile, then the attribute cannot be changed; given a custom attribute not mapped to a claim, then it never appears in tokens.
- AS-USR-11 [FR-USR-006] Given an email change, when requested, then the old address stays valid and is notified until the new one is verified.
- AS-USR-12 [FR-USR-007] Given a 10 000-row import with 12 invalid rows, when run, then a per-row error report is produced and valid rows are created; a dry-run changes nothing; imported bcrypt hashes are rehashed to Argon2id on first login.
- AS-USR-13 [FR-USR-008] Given a bulk suspend of 100 users with 3 missing ids, when run, then 97 succeed and 3 fail with per-item results.
- AS-USR-14 [FR-USR-009] Given an account deletion request, when the 14-day grace passes, then PII is anonymised, a tombstone remains and user.deleted is emitted; within grace the user may cancel.
- AS-USR-15 [FR-USR-010] Given logins and a password change, when the user opens activity history, then those events appear and only the user's own events are visible.
- AS-USR-16 [FR-USR-004] Given a Suspended user, when login, token refresh or introspection occurs, then each is refused (BR-012).
- AS-USR-17 [FR-USR-003] Given no breached-password list is loaded, when a password is set, then the breached check is skipped, an operator warning exists in the health view, and the other policy rules still apply; given a loaded list, a password on it is rejected.
- AS-USR-18 [FR-USR-001] Given an administrator without a recent second factor, when they suspend, deactivate, archive or unlock a user, then 403 `auth.step_up_required` and nothing changes; reactivating and restoring need none (owner decision 2026-11-25).
- AS-USR-19 [FR-USR-001] Given an organization whose only owner who can sign in is one user (other owners may exist but are not `Active`), when anyone suspends, deactivates or archives that user, or removes their `organization-owner` role, then 409 `owner.last_owner` and nothing changes; two such attempts at the same moment on two owners leave one of them able to sign in (owner decision 2026-11-25).

## 5. Non-functional requirements
Applicable (see `docs/requirements/nfr-catalogue.md`): NFR-SEC-001, NFR-SEC-003, NFR-SEC-004, NFR-OBS-001, NFR-MAINT-001, NFR-PERF-004.

## 6. Security and abuse cases
| Abuse case | Description | Primary controls |
|---|---|---|
| AB-09 | User enumeration (login, reset, registration) | Uniform responses and timing, rate limits |
| AB-10 | Credential stuffing / brute force | Progressive lockout, IP and account counters, breached password check |

## 7. Edge cases and design notes
- uniform response for reset on unknown email; reused reset token rejected; suspended user rejected at login, at token refresh and at introspection (BR-012); duplicate verified email in same organization rejected, same email in another organization allowed.

## 8. Out of scope
- Capabilities assigned to other modules, and R2/R3 items listed in `docs/requirements/release-roadmap.md`.

## 9. Open questions
- **Decided 2026-12-01 (owner), password change, forced change and expiry:** questions Q1 to Q8 and details D1 to D6 of `proposal-password-change.md`, accepted as proposed. Q8 changes the Account Portal client's scopes of 2026-11-25 (spec 018).
- **Decided 2026-11-27 (owner), known browsers** (gap G-18: anyone who knows a username could keep the account locked). A browser that completed a sign-in to an account is **known** for it for **90 days** from its last one. It has its own limit of 5 failures with the same progressive lock; the account's lock does not apply to it. All other browsers share the account's lock, so guessing by someone without such a browser is no easier. A password reset or change ends it for all of the account's browsers. Accepted gap: a new browser, or one whose cookies were cleared, can still be locked out. Lock per network address was offered and not chosen. Only the password lockout changes; the second step's lockout stays per account.
- **Implementation choices, not owner decisions:** known means all steps of the sign-in succeeded, not the password alone. The cookie holds a random value, replaced at every sign-in; the database keeps its hash. One browser can be known for 5 accounts, one account keeps its 20 most recent browsers. A sign-in from a known browser leaves an account lock that is in force, and its count, as they are; otherwise it resets the account's count as any sign-in does. An administrator's unlock is offered when the account or any of its browsers is locked.
- **Decided 2026-11-27 (owner), lockout emails** (gap G-18: nobody was told that an account is locked or being attacked). All three temporary locks are told: the account's password lock, a known browser's password lock and the second step's lock. At most **one email per user and type in 24 hours**. The email says what was locked, when and what to do, with **no network address and no link**. It is **always on**: organizations have no setting for it. Only users with a verified email can receive it.
- **Implementation choices, not owner decisions:** every lock publishes an event in the transaction that sets it (`user.locked`, `mfa.locked`; ids and the type only), also when no email follows; the Worker sends the email. The 24 hours run from the start of the last lock that was told. The built-in `security-alert` template is used, so an organization's own version of it applies. English only, like the other security notices.
- **Choice of 2027-01-02, registration approval (FR-USR-002; made under the owner's "choose for me", reversible):** there is no `PendingApproval` state. With `registration.requireApproval` (default off) a verified registration stays `Pending`, so it cannot sign in, until an administrator activates it (`user.activate`); refusing it is archiving or deleting it. It cannot be invited, registered again or cleaned up meanwhile. The person is mailed when their account starts to wait and when it is approved (`account-notice` template, English only, no link); administrators are mailed too (AS-USR-55; architect choice of the same day, reversible, following the waiting-device mail), and a refused registration gets no mail.
- Breached-password list: operator-supplied, no bundled list, update cadence set by the operator (quarterly recommended); an offline k-anonymity-style list such as the Pwned Passwords download is the recommended source, and the operator checks its licence terms *(decided by owner delegation 2026-11-20)*.
- **Decided 2026-12-16 (owner), clean-up of unconfirmed registrations (FR-USR-002, gap G-24):** kept 7 days after the last 24 hour link ended; AS-USR-52. The owner chose "hard delete, one audit event per organization-day count"; two parts could not be built as chosen and were settled by the architect for the owner to confirm: the hosts may not delete users (FR-FND-009), so the row is overwritten as in account deletion; and the audit store records no counts, so one event per emptied user (no address) is written.
- **Decided 2026-12-14 (owner, "accept all"), account deletion and data export (FR-USR-009):** `docs/requirements/proposal-account-deletion-export.md` points 1 to 12; AS-USR-47 to AS-USR-51.
- Account-deletion grace of 14 days: **confirmed** *(decided by owner delegation 2026-11-20)*.
## 10. BRS coverage
| FR | BRS reference |
|---|---|
| FR-USR-001 | USR-002/009/012/013, §5.3; BR-001 |
| FR-USR-002 | USR-001/004/018, §10.3 |
| FR-USR-003 | USR-006/007, SEC-002/003 |
| FR-USR-004 | USR-008, SEC-013; BR-012 |
| FR-USR-005 | USR-003/011/014 |
| FR-USR-006 | §5.3; USR-005 |
| FR-USR-007 | USR-010, BR-024 |
| FR-USR-008 | USR-017 |
| FR-USR-009 | USR-013, §8.3, F-10 |
| FR-USR-010 | USR-015 |

## Planned extension (R1.1), not yet specified
- **Signup items and avatar.** Configurable signup items per organization (which profile fields are asked, required, order, validation) and a user avatar (upload through the 019 storage provider, size and type limits, scanned and re-encoded). To be specified as new FRs before R1.1 starts (BRS-v1.1 A-18).
