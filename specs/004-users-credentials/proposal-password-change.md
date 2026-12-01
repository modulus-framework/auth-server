# Proposal: password change, forced change and expiry (rest of FR-USR-003)

> **Status: accepted by the owner 2026-12-01 as written (Q1 to Q8, D1 to D6).** The requirement is in `spec.md` (FR-USR-003), which is the text that holds; progress is in `tasks.md`.

## 1. Decided by the owner (2026-12-01)
| # | Question | Decision |
|---|---|---|
| Q1 | What to specify now | Change by the user, forced change (`must_change`) and optional expiry, together |
| Q2 | Where a user changes the password | The page `/auth/account/security` **and** `POST /account/v1/password:change` |
| Q3 | What the user must prove | The current password, always. Wrong ones count towards the lockout and the rate limits. A user with an authenticator also needs a session that passed the second step |
| Q4 | Sessions after a change | Keep only the session that made the change; end all others and all refresh tokens; send a security email |
| Q5 | What forces a change | A new administrator operation with step-up, **and** every initial password an administrator sets |
| Q6 | Open access when forced | All sessions and refresh tokens end at once |
| Q7 | Expiry | Off by default, 30 to 365 days, counted from when the password was last set |
| Q8 | Tokens for the account API | A reserved `account` scope that only the organization's Account Portal client gets in a user sign-in. This changes the client scope decision of 2026-11-25 (spec 018: `openid profile email`) |

## 2. Requirement (additions to FR-USR-003)
**Change by the user.**
- A signed-in, `Active` user replaces their password by giving the current one and a new one. A user with an authenticator needs a session (for the API: a token) that passed the second step.
- The new password must meet every rule in force: minimum length, username, address and organization name, the breached list, and history (which includes the current password). A refused password changes nothing.
- A wrong current password counts as a failed sign-in: on the known browser's count when the page is used from a known browser, otherwise on the account's. While that count is locked, a change is refused even with the right password, with the same answer as a wrong one. The lock and its email work as at sign-in.
- A change that succeeds, in one transaction: stores the password, ends reset links, forgets the account's known browsers, clears `must_change`, ends every other session and **all** refresh tokens, writes the audit record `user.password.change` and queues the security email. On the page, the session that made the change gets a new cookie value and stays; its refresh tokens end like all others. Through the API, the session behind the token stays. Access tokens already issued work until they expire.
- No audit record, event, log or email holds either password.

**Forced change (`must_change`).**
- A password is marked when (a) an administrator sets it as the initial password at user creation, or (b) an administrator uses the new operation `POST /admin/v1/organizations/{organizationId}/users/{userId}:require-password-change`. Passwords the user chooses (first-run setup, invitation, self-registration, reset, change) are never marked, and clear the mark.
- The operation needs the new permission `user.require_password_change` and step-up. It marks the password and ends all of the user's sessions and refresh tokens in the same transaction, with the audit record `user.password.require_change`. It answers 204, also when the mark is already there (sessions are ended again). A user with no password: 409 `user.no_password`. An administrator may use it on their own account.
- A marked user signs in as usual (password, then the second step or the forced enrolment) and then **must choose a new password before any session or code exists**. The step does not ask for the current password again. The same password rules apply.

**Optional expiry.**
- `settings.password.expiryDays`: a whole number from 30 to 365; absent means off, the default. The Console's settings screen offers it. The Platform Organization has no settings, so its passwords do not expire.
- A password older than the number in force, counted from when it was last set, is treated at the **next password sign-in** like a marked one. Open sessions, refresh tokens and authorization requests that use them are not affected. Turning expiry on or shortening it applies to existing passwords at once.
- If the setting cannot be read or is not valid, a password sign-in is refused (fails closed), as for other settings.
- **Fix needed:** converting a stored hash at sign-in must no longer update `changed_at`. Accounts already converted carry the conversion date, so they expire later than their real age says.

**Account API.**
- `/account/v1/password:change` accepts only a user's access token that has the `account` scope, was issued to that organization's Account Portal client, and belongs to the organization of the host. No other client gets the scope in a user sign-in, and no service client gets it at all. A token of an ended session is refused. The user is always the token's subject; nothing in the body names a user or organization.
- Existing Account Portal clients get the scope by migration.
- **No product client can call it yet:** the portal's BFF does not exist. It is proved by tests and by the stack check, which reads the client secret with the development root token.

## 3. Scenarios
- AS-USR-35 [FR-USR-003] Given a signed-in user, when they give the right current password and a new one that meets the rules, then the new one signs in and the old one does not; other sessions and every refresh token are ended; the page's session continues under a new cookie value; reset links and known browsers are gone; one `user.password.change` record exists and one security email is queued.
- AS-USR-36 [FR-USR-003] Given a new password that breaks a rule, is breached, or is one of the recent ones, when submitted, then it is refused with that rule's code and nothing changes, no session ends and no email is sent.
- AS-USR-37 [FR-USR-003] Given 5 wrong current passwords in a row, then the sign-in lock starts as at sign-in and its email is sent; while it lasts the right current password is refused with the same answer; the page and the API are also rate limited.
- AS-USR-38 [FR-USR-003] Given a user with an authenticator, when the session or token did not pass the second step, then the change is refused and nothing changes. Given a forged or missing anti-forgery value, no session, or another organization's host, then the page changes nothing.
- AS-USR-39 [FR-USR-003] Given an initial password set by an administrator, when the user signs in with it, then no session or code exists until they choose a new password that meets the rules; afterwards the sign-in completes and the next one does not ask again.
- AS-USR-40 [FR-USR-003] Given a marked user with an authenticator, when they sign in, then the second step comes before the new password, and neither the password alone nor the change step skips it. The change step's state is single use, lasts 5 minutes, works only on its host and browser, and is void if the password or the account's status changed meanwhile.
- AS-USR-41 [FR-USR-003] Given an administrator with step-up and the permission, when they require a change, then the user's sessions and refresh tokens end, the next sign-in asks for a new password, and the audit record exists; without step-up 403 `auth.step_up_required`, without the permission 403, for another organization's user 404, for a user without a password 409 `user.no_password`, and nothing changes.
- AS-USR-42 [FR-USR-003] Given a marked password, when the user completes a password reset instead, then the mark is gone. Passwords chosen at first-run setup, invitation acceptance and self-registration are not marked.
- AS-USR-43 [FR-USR-003] Given expiry of 90 days, when a user signs in with a password set 91 days ago, then they must choose a new one; with one set 89 days ago they sign in. Open sessions and refresh token exchanges of the first user continue. With no setting, no password expires.
- AS-USR-44 [FR-USR-003] Given `expiryDays` of 29, 366, a fraction or text, when saved or imported, then 422. Given a stored value that is not valid, then password sign-ins are refused.
- AS-USR-45 [FR-USR-003] Given a password whose stored hash is converted at sign-in, then the time it was last set does not change.
- AS-USR-46 [FR-USR-003] Given the account API, when the call carries a user token of the Account Portal client with the `account` scope, then a change works as on the page (the session behind the token stays); a token without the scope, of another client, of a service client, of another organization or of an ended session is refused and nothing changes.
- AS-APP-17 [FR-USR-003] Given any client but the organization's Account Portal client, when it asks for the `account` scope in a user sign-in or as a service client, or an administrator tries to give it that scope, then it is refused.

## 4. Details I chose; change any of them
| # | Detail | Why |
|---|---|---|
| D1 | New permission `user.require_password_change`, held by `organization-owner`, `organization-admin` and `security-admin` | The roles that hold `user.invite`. Reusing `user.update` would leave `security-admin` out |
| D2 | A forced change sends **no email of its own**; the user learns of it at the next sign-in | The user is signed out and may not know why. An email would be a small addition |
| D3 | The sign-in rate limits' numbers (10 a minute, 30 in 10 minutes), counted per organization and address on the page and per organization and user on the API | The API will be called by a BFF, so many users would share one address |
| D4 | No warning before a password expires | Not asked for; needs its own mail and schedule |
| D5 | Admin-set initial passwords created **before** this is built are not marked | Nothing records how a password was set |
| D6 | The user's admin API resource gets a read-only `mustChangePassword` | So an administrator can see the mark. Expiry is not included in it |

## 5. Limits that stay
- A strangers' lock (gap G-18) also stops a password change from an unknown browser or through the API.
- Whoever has a stolen session and the current password can change it, and the real user is then signed out; the email and a reset are their way back.
- An access token issued before a change or a forced change works until it expires (10 minutes), the admin API excepted if it already refuses a revoked token.
- Expiry does not reach a user who never signs in with a password again while their session and tokens live.

## 6. Contract and storage changes
- `specs/004`: `changePassword` gets `403` and a description (additive; it has never been implemented). New operation `:require-password-change`. New read-only user field (D6). Module 001: `settings.password.expiryDays`. Permission catalogue: one new permission. All go in `contract-changes.md`.
- Users: column `must_change` (new migration, numbered after the two `0012` files). Applications: the `account` scope on Account Portal clients. Authorization: the permission.
- The migrator must run on upgrade.

## 7. Build order (tasks to add on acceptance)
1. The `changed_at` fix, with its test.
2. Change service and the page (AS-USR-35 to 38).
3. `must_change`: storage, sign-in step, initial passwords (AS-USR-39, 40, 42).
4. The administrator operation, permission and contract (AS-USR-41).
5. Expiry setting, sign-in rule and Console field (AS-USR-43, 44).
6. The `account` scope and the account API (AS-USR-46, AS-APP-17).
7. Compose check through the stack, deployment notes, status and gap documents.

Each step: tests first, then code, build and tests green, its own commit.
