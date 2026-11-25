# Feature Specification (OUTLINE): Passkeys and security keys (WebAuthn/FIDO2)

**Spec ID**: `100-passkeys` · **Release**: R2 · **Status**: Outline (not yet specified) · **BRS sources**: §5.5, §5.6 (passkey part), §10.4, AC-013, BRS-v1.1 A-13, A-16 · **Depends on**: 004, 010 (authenticator contract, FR-MFA-008), 011 (device-bound proof, optional)

> Outline only. Expand into a full spec (stories, EARS requirements, Given/When/Then scenarios) before the release it belongs to starts. Excluded from completeness checks until Status changes.

## Candidate requirements
- Registration and authentication per WebAuthn/FIDO2 using fido2-net-lib (MIT, version to be verified), implemented as authenticators behind the 010 contract (`IAuthenticator`, FR-MFA-008), usable as a primary (passwordless) and a secondary factor.
- **Passkeys:** discoverable credentials, sign-in with conditional UI (browser autofill), user verification required for passwordless, multiple passkeys per user with names and authenticator metadata.
- **Security keys (roaming FIDO2/U2F):** as a second factor and, when the key supports a PIN and user verification, as passwordless; several keys per user; enrolling a spare is recommended at registration.
- **Synced versus device-bound:** record the backup-eligible and backup-state flags at registration and at each use. Policy can require device-bound credentials or allow synced passkeys. A passkey counts as a device-lock proof (ADR-019, `proof_type=webauthn`) only when it is device-bound.
- Attestation policy default `none`; optional `direct` with an allow-list of authenticator models (AAGUID), using FIDO Metadata Service data if its licence permits.
- Origin and relying-party id validated server-side (AB-27); signature counter and clone detection where the authenticator supports it; rename, remove and add require recent re-authentication; every use audited.
- Passkey-only (passwordless) policy, with a recovery path no weaker than the strongest enrolled factor (no silent fallback to SMS or email OTP, AB-27).
- Relying-party id bound to the organization hostname; per-organization relying-party name.
- Lost security key or passkey: recovery via another enrolled strong factor or recovery codes, with an administrator-assisted path (step-up, audited, user notified).

## Decisions *(decided by owner delegation 2026-11-20; confirm or override in `open-questions.md`)*
- **Hostname change:** the relying-party id is the organization's exact primary hostname (never a shared parent domain, which would let a credential cross organizations). Changing the primary hostname of an organization that has registered passkeys is a guarded operation: the console shows the number of affected users, requires step-up and explicit confirmation, and warns that those passkeys stop working. Affected users sign in with another factor or recovery and re-register. Adding a custom domain does not affect existing passkeys; it does not carry them over either.
- **Attestation formats at R2:** `none` (default), `packed` and `fido-u2f`, with an organization-managed AAGUID allow-list entered by administrators. `tpm`, `apple` and `android-key` follow when a policy needs them. The FIDO Metadata Service is **not** used at R2; it can be added later once its terms are verified.
