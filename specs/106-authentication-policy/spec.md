# Feature Specification (OUTLINE): Authentication policy and assurance levels

**Spec ID**: `106-authentication-policy` · **Release**: R2 · **Status**: Outline (not yet specified) · **BRS sources**: §5.5, §5.6 (enforcement), BRS-v1.1 A-16 · **Depends on**: 005, 009, 010 (authenticator contract and capabilities)

> Outline only. Expand into a full spec (stories, EARS requirements, Given/When/Then scenarios) before the release it belongs to starts. Excluded from completeness checks until Status changes.

## Candidate requirements
- An authentication policy per organization with tightening-only overrides per unit, group, application and user: allowed methods, required assurance, passwordless allowed or required, enrollment grace period, preferred method order. R1 already has the subset in FR-MFA-004.
- **Assurance classes derived from authenticator capabilities, not method names** (ADR-020): single-factor, multi-factor, phishing-resistant multi-factor. Mapped to `acr`, to RFC 8176 `amr` values, and to NIST SP 800-63B assurance levels; exact `acr` URIs to be defined.
- Required assurance for administrator roles (phishing-resistant by default for platform and organization administrators *(proposed)*) and per application through `acr_values`, with step-up when the current session is below the required class.
- No silent downgrade: recovery and fallback are never weaker than the strongest enrolled factor; removing the last strong factor needs re-authentication and follows administrator rules (AB-27).
- Policy simulation before enforcement (who would be blocked), like device lock `monitor`; coverage report by method, including users who only have restricted authenticators (SMS, voice, email OTP).

## Decisions *(decided by owner delegation 2026-11-20; confirm or override in `open-questions.md`)*
- **`acr` values:** `urn:synvro:acr:sf` (single factor, comparable to NIST AAL1), `urn:synvro:acr:mfa` (two or more factors, comparable to AAL2) and `urn:synvro:acr:phr` (phishing-resistant multi-factor). The AAL3 comparison is only claimed where hardware attestation exists (later). `amr` uses RFC 8176 values.
- **Administrator defaults:** platform owners and platform administrators require `phr` after a grace period for enrollment (a passkey or security key must be enrolled first, so no one is locked out); organization administrators and security administrators require `mfa` by default and can be raised to `phr` per organization. An organization can lower nothing below the platform floor.
