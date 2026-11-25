# ADR-020: Authentication methods architecture

- **Status:** Accepted (2026-11-20, on the owner's instruction to make the spec pack implementation-ready)
- **Date:** 2026-11-20
- **Deciders:** project owner
- **Requirement:** BRS-v1.1 A-16; specs 010 (FR-MFA-008), 100, 104, 105, 106

## Context
Beyond password and TOTP, the platform must support one-time passwords by email, SMS and voice, passkeys and security keys (WebAuthn/FIDO2), and mobile push approval. Methods differ widely in strength: a passkey resists phishing, a push prompt can be fatigued, SMS can be intercepted or SIM-swapped. Administrators need to say "require a phishing-resistant method for admins" without enumerating method names, and new methods must not require changes to the login pipeline.

## Options considered
(a) Hard-code each method in the authentication-flow module (009). Every new method changes the pipeline and the policy code.
(b) One authenticator contract with a capability descriptor; the pipeline and policy work on capabilities and assurance classes, not method names.
(c) Scriptable, tenant-defined authentication flows (as some servers offer). Rejected: it introduces tenant code execution and an injection and review surface that the project forbids elsewhere (BRS §5.19, no tenant JavaScript) and makes assurance impossible to reason about.

## Decision
Option (b).
- **Contract:** `IAuthenticator` (owned by 010, FR-MFA-008) with a capability descriptor: `method_id`, factor type, roles (`primary`, `secondary`, `recovery`), ceremonies, and assurance properties `phishing_resistant`, `device_bound`, `user_verification`, `restricted`, plus the RFC 8176 `amr` values emitted. 009 consumes the registry; 100, 104 and 105 depend on 010 only.
- **Assurance classes** come from capabilities: single-factor, multi-factor, phishing-resistant multi-factor, mapped to `acr`/`amr` and NIST SP 800-63B levels (spec 106). Policy and per-application `acr_values` target classes, not methods.
- **No silent downgrade (AB-27):** fallback and recovery are never weaker than the strongest enrolled factor; removing the last strong factor needs re-authentication.
- **Restricted authenticators:** SMS and voice OTP are `restricted`; policy can forbid them for administrators or when a stronger factor exists. They carry mandatory abuse and cost controls (AB-25).
- **Push approval:** delivered as an open protocol plus iOS and Android SDKs and a reference sample app; customers embed it in their own app and supply their own APNs and FCM credentials (plain HTTP adapters, no vendor SDK). Number matching and context display are mandatory, with prompt rate limits and a signed approval (JWS) from a hardware-backed key (AB-26). It reuses the device-key model of ADR-019 and can serve as `existing-device` approval for device lock.
- **Passkeys and device lock:** a WebAuthn credential counts as a device-lock proof only when it is device-bound (not backup-eligible), because a synced passkey is not tied to one device.
- **Release shape:** R1 freezes the contract and delivers TOTP and recovery codes through it (email OTP in R1.1); passkeys and security keys, phone OTP and the policy module in R2; push in R3.

## Consequences
- Adding a method is a new module that implements one contract; the login pipeline is unchanged.
- The contract must be right in R1; getting it wrong forces a breaking change later, so FR-MFA-008 has its own scenario and is reviewed against the R2 and R3 outlines.
- Capability metadata becomes security-relevant data: a method that over-claims (for example marks itself phishing-resistant) would weaken policy, so descriptors are code-defined and covered by tests, not tenant-editable.
- Several new dependencies and external services (WebAuthn library, SMS providers, APNs and FCM, FIDO Metadata Service) each need licence and terms verification before use.
