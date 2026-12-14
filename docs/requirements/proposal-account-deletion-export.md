# Proposal: account deletion and data export (FR-USR-009, FR-ACC-001)

**Status: accepted by the owner 2026-12-14 ("accept all", all 12 points).** Scenarios AS-USR-47 to AS-USR-51 of spec 004. Built 2026-12-14 (spec 004 tasks).

Already decided: a user requests deletion, may cancel within a 14 day grace period (owner delegation 2026-11-20), then personal data is anonymised, a tombstone stays, `user.deleted` is published; audit rows keep ids only; legal hold overrides deletion; the export covers profile, consents, sessions and activity (spec 004, ADR-018).

The spec and contract 004 cannot be built as they stand: nothing cancels or shows a request, and nothing downloads an export. Each point below has a recommendation.

## Deletion
1. **The account during the grace period** stays usable, so the owner of the account can sign in and cancel. Requesting ends every other session and its tokens, and sends a mail that says when the account will be deleted and how to cancel.
2. **Proof it is really the user:** the request carries the current password, and a second-step code when an authenticator is set up. A session alone is not enough. (Contract: additive fields `currentPassword`, `code`; refused with 422 when missing or wrong, counted by the existing lockout.)
3. **Show and cancel:** add `GET /account/v1/deletion-request` (the date, or 404) and `DELETE /account/v1/deletion-request` (cancels, idempotent). Both additive.
4. **Refused with 409:** the last organization owner, and anyone holding a platform administrator role. They hand the role over first.
5. **Legal hold on the organization:** the request is accepted and the anonymisation waits until the hold is released; the user is not told of the hold. *This is a legal choice; say so if refusing the request is preferred.*
6. **What is removed when the date passes** (Worker job, one user per transaction, repeatable after a failure): username becomes `deleted-<user id>`; display name, language, time zone and attributes are cleared; e-mail addresses are overwritten and unverified, the password hash made unusable (the hosts may not delete these rows, FR-FND-009); password history, authenticator, recovery codes, consents, role assignments, known browsers and open reset, registration and invitation tokens are deleted; sessions and tokens are ended. Status becomes `Deleted`.
7. **Kept:** audit rows (ids only) and the mail delivery history (recipient is a hash) until their own retention removes them.
8. **Irreversible:** after the date there is no restore except from a database backup.
9. **Not in this slice:** deletion by an administrator (`DELETE .../users/{userId}`). It can reuse the same routine later.

## Export
10. **No file is stored.** `GET /account/v1/data-export` records the request and answers 202 as the contract says; an added `GET /account/v1/data-export/{jobId}` builds the JSON document when it is downloaded, for that user only, for 24 hours. A stored export would be one more copy of personal data to protect and erase.
11. **Contents:** profile, e-mail addresses, authenticator status (no secret), roles, sessions, consents and the user's own sign-in and account audit events. Never a password hash, secret, token or recovery code.
12. **Limit:** 5 exports a day per user; each request and download is audited.
