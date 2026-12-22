# Proposal: the Account Portal's MFA API names methods, not only TOTP

**Status:** Part 1 (the `methods` list) **decided and built 2026-12-22** (owner: "decide for me which is best"; recorded in `contract-changes.md`). Parts 2 and 3 wait for the first real second method. Under FR-MFA-008 / AS-MFA-09 (spec 010).

## Why
Since 2026-12-22 the sign-in, enrol-at-login and the step-up checks (password change, account deletion) find a person's second-step methods through `IAuthenticatorRegistry`; a new method needs no change in module 009. The **Account Portal API** is still TOTP-shaped: `GET /account/v1/mfa` returns `totpEnabled`, and enrolment is `POST /account/v1/mfa/totp:begin|:confirm` with `TotpBegin` (secret, otpauth URI). A new method (passkeys, phone OTP, ...) could sign people in but could not be enrolled or listed in the Account Portal without a further contract change each time.

## Proposed (additive; nothing existing changes)
1. `MyMfa` gains `methods`: the person's enrolled methods, `[{ "methodId": "totp", "role": "secondary" }, { "methodId": "recovery_code", "role": "recovery" }]`, strongest first. `totpEnabled` and `recoveryCodesRemaining` stay, as they are today.
2. New generic enrolment: `POST /account/v1/mfa/methods/{methodId}:begin` (200 `{ methodId, data: { name: value } }`, shown once; 404 `mfa.method_unknown` when the id is not a registered method or does not declare the enrol ceremony; 409 `mfa.already_enrolled`), and `POST .../{methodId}:confirm` with `{ code }`. Same session rules as the TOTP routes. The `/totp:*` routes remain and behave as now (they are the `totp` case).
3. Removal stays as it is until a second method exists; then `POST .../{methodId}:remove` on the same pattern.

## Questions, with a recommendation
| # | Question | Recommendation |
|---|---|---|
| 1 | Add the generic routes now, or when the first real second method is built? | When the first one is built: nothing can use them today, and the shape (data keys, confirmation input) is best fixed by a real method. Do the `methods` list now, since it costs one field. |
| 2 | Remove the TOTP routes later? | No; keep them for the life of contract v1 (breaking-change gate). |
| 3 | Must a person's methods be visible to the Console admin API too? | Yes, as `GET .../users/{userId}/mfa` follow-up; separate proposal. |

## Not part of this proposal
The admin MFA reset and the MFA history already name `methodId` and need no change.
