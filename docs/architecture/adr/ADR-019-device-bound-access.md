# ADR-019: Device-bound access (device lock)

- **Status:** Accepted (2026-11-20, on the owner's instruction to make the spec pack implementation-ready)
- **Date:** 2026-11-20
- **Deciders:** project owner
- **Requirement:** BRS-v1.1 A-15; spec 011 (FR-SES-005..012), 009 (FR-AUT-009), 007 (FR-OID-007)

## Context
An administrator must be able to require that users sign in, and obtain authorization codes and tokens, only from devices the organization has authorised. BRS §5.11 already says a device identifier is not proof of ownership: cookies, IndexedDB contents and client-generated IDs can be copied or forged. The control has to defeat stolen passwords, stolen session cookies and stolen refresh tokens used from an attacker's machine, without a hardware or MDM dependency in R1.

## Options considered
(a) IP or network allow-list. Weak: users move, networks are shared, and it says nothing about the device.
(b) "Known device" by cookie or browser fingerprint (the usual "remember this device"). Copyable, so it is not a security control (and already used only as a convenience in FR-MFA-005).
(c) Mutual TLS with client certificates. Strong, but certificate issuance and distribution is an operational burden and breaks many browsers' UX.
(d) WebAuthn device-bound credential. Hardware-backed and excellent, but passkeys are R2 (module 100) and sync-capable passkeys are not device-bound.
(e) MDM/EDR compliance signal (Entra Conditional Access, Okta Device Trust style). Valuable, but needs per-vendor integration and is out of R1 scope.
(f) A per-device asymmetric key generated on the device (browser WebCrypto ECDSA P-256 with `extractable: false`, or the Secure Enclave / Android Keystore on native), registered through a server-issued enrollment challenge, an approval workflow, and a proof-of-possession signature over a single-use server challenge on every sign-in.

## Decision
Option (f), designed so that (d) and (e) plug in later as additional `proof_type` values behind the same `IDeviceGate`.

- **Policy:** `off` (default) | `monitor` | `enforce`, organization default, tightenable per unit, group, application and user, never loosenable. `approval_mode` is `admin` (default), `existing-device` or `enrollment-code`. `max_devices_per_user` defaults to 3 *(proposed)*.
- **Enforcement point:** a pipeline step after primary credentials and MFA, so the outcome reveals nothing about accounts (AB-09). With `enforce`, no session, SSO continuation, authorization code or token is issued without a valid signature from an `Approved` device of that user. `prompt=none` returns `login_required`.
- **Binding:** sessions and refresh-token families record `device_id`. Device state is re-checked on every refresh, introspection and userinfo. Suspend or revoke kills the bound sessions and families immediately.
- **Challenge:** single-use, 60 s TTL, stored in PostgreSQL (Valkey is only a cache). Proof covers the challenge, issuer and user so it cannot be replayed across organizations or users.
- **Fail closed:** if device state cannot be read from Valkey it is read from PostgreSQL; if that fails, access is denied (Constitution XI).
- **Enrollment:** only after full authentication, producing a `Pending` registration with no session. A device cannot approve itself. Codes are single-use, hashed and short-lived. Pending requests expire.
- **Rollout and recovery:** `monitor` mode reports would-be denials and users without an approved device. The self-lockout guard refuses `enforce` if the acting administrator has no approved device. An organization owner or security administrator can drop to `monitor` or `off` with step-up.
- **State machine:** `Pending → Approved ⇄ Suspended → Revoked`; `Pending → Rejected | Expired` (`docs/architecture/state-machines.md`).
- **R1 scope:** browsers. Native-app attestation, TPM/Secure Enclave attestation, MDM signals and DPoP sender-constrained access tokens are R2.

## Consequences
- Stolen credentials, a copied session cookie or a stolen refresh token are useless on another machine, and revoking a device ends its access at once.
- Honest limits, documented in the spec: malware on the enrolled device can still use its key; and an already-issued access token stays valid until it expires (default 10 min) unless the resource uses reference tokens (ADR-005). DPoP in R2 closes the second gap.
- Requires first-party JavaScript on the auth pages (nonce CSP, never tenant-supplied). Browsers without WebCrypto or with JavaScript disabled cannot satisfy `enforce`; this is intended.
- Browser key storage is per browser profile: the same laptop with two browsers is two devices. Clearing site data destroys the key, so the user re-enrolls.
- Adds `device_policies`, `device_enrollment_codes` and `device_challenges` tables to the `sessions` schema, a notification template set, and Console and Account Portal screens.
- Enabling `enforce` on an organization is a lockout risk. The guard, `monitor` mode and the emergency downgrade exist to manage it, and the rollout guidance belongs in the runbooks.
