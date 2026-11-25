# Feature Specification (OUTLINE): Mobile push authentication

**Spec ID**: `105-push-authentication` · **Release**: R3 · **Status**: Outline (not yet specified) · **BRS sources**: BRS-v1.1 A-16 (new; not in BRS v1.0) · **Depends on**: 004, 010 (authenticator contract), 011 (device key model, ADR-019), 003

> Outline only. Expand into a full spec (stories, EARS requirements, Given/When/Then scenarios) before the release it belongs to starts. Excluded from completeness checks until Status changes.

## Decision *(decided by owner delegation 2026-11-20; confirm or override in `open-questions.md`)*
Synvro ships an **open push-authentication protocol and mobile SDKs (iOS and Android)**, not a store-published authenticator app. Customers embed approval in their own mobile app, and each organization supplies its own push credentials. A small **reference sample app** is provided for integration testing and demos only. This keeps scope to a protocol, two SDKs and a sample, and keeps push credentials and the app identity under the customer's control.

## Candidate requirements
- **Provider abstraction `IPushProvider`** with APNs and FCM adapters that call their HTTP APIs directly (no vendor SDK dependency); each organization stores its own APNs key and FCM service-account credential in OpenBao by reference. Push payloads carry only an opaque challenge id and the issuer (no personal data), a short time to live, and a collapse key.
- **Enrollment** from the Account Portal after recent re-authentication: the portal shows a QR code or enrollment code (single use, short expiry, bound to the user and organization). The SDK generates a hardware-backed key pair (Secure Enclave on iOS, Keystore or StrongBox on Android) whose use requires biometrics or the device PIN, then registers the public key and the push token. The registration is a device registration with `proof_type=native-key` (ADR-019, same state machine). Optional platform attestation (App Attest, Play Integrity) is recorded when the organization policy asks for it.
- **Challenge and approval:** at the sign-in step the server creates a challenge `{challenge_id, nonce, number, context, expiry}` and sends the push. The sign-in screen shows a two-digit **number**; the app fetches the challenge (a request signed with the device key) and shows the context (application, organization, approximate location when available, time) with three candidate numbers; the user picks the matching number and confirms with biometrics. The app answers with a **JWS signed by the device key** over `{challenge_id, nonce, decision, selected_number, issuer, timestamp}`; the server verifies it, checks the number, expiry and single use, and the waiting sign-in page continues. Number matching is mandatory (AB-26).
- **Endpoints (versioned `/push/v1`)**: enroll, challenge fetch, challenge respond, device list and revoke. Sign-in pages poll or subscribe to the challenge status on the server.
- **Fatigue controls:** at most 3 pending prompts per user, a cooldown between prompts, expiry 60 s *(proposed)*, a 15 minute push lock after 3 consecutive denials or timeouts *(proposed)*. "This wasn't me" raises a security event and flags the account for password reset and review.
- **Degraded modes:** QR-scan challenge (the sign-in page shows a QR; the app scans it and responds, no push needed) when the push provider is down or the user declines notifications; otherwise another enrolled factor per policy. A push outage never falls back silently to a weaker method (AB-27).
- **Reuse:** the approval channel for device lock `approval_mode=existing-device` and for step-up; push devices appear in the device list and can be suspended or revoked like any device.
- **SDK licence:** MIT, as the rest of the product (ADR-015).

## Open questions
- None blocking outline; APNs and FCM service terms are tracked as a verification item in `docs/compliance/dependency-inventory.md`.
