# Feature Specification (OUTLINE): Phone and SMS/voice one-time passwords

**Spec ID**: `104-phone-otp` · **Release**: R2 · **Status**: Outline (not yet specified) · **BRS sources**: §5.5 (Phone + OTP P1, SMS OTP P2), BRS-v1.1 A-13, A-16 · **Depends on**: 003, 004, 010 (authenticator contract)

> Outline only. Expand into a full spec (stories, EARS requirements, Given/When/Then scenarios) before the release it belongs to starts. Excluded from completeness checks until Status changes.

## Candidate requirements
- A verified phone number (E.164) as a user attribute, as a login identifier ("Phone + OTP"), and SMS or voice one-time passwords as a second factor, implemented as authenticators behind the 010 contract.
- Provider abstraction per organization (`ISmsProvider`, `IVoiceProvider`; R1 ships the interface only, A-13): a generic HTTP provider adapter plus vendor adapters to be chosen; provider credentials in OpenBao by reference; delivery status callbacks; optional failover between providers.
- Code rules: random digits, short expiry, single use, hashed at rest, attempt limit, resend cooldown; the same rules as email OTP (spec 010) unless stricter.
- **Abuse and cost controls (AB-25):** per-destination, per-IP, per-account and per-organization quotas; country and prefix allow-list; premium-rate blocking; a daily cost ceiling per organization with an alert; uniform responses so numbers and accounts cannot be enumerated.
- SMS and voice are **restricted** authenticators (NIST SP 800-63B): policy (106) can forbid them for administrators or when a stronger factor is enrolled; a SIM-swap signal hook is left for 202.
- Changing a phone number requires re-authentication and notifies the previous number or email.

## Decisions *(decided by owner delegation 2026-11-20; confirm or override in `open-questions.md`)*
- **Providers:** Synvro does not resell SMS or voice. Each organization connects its own provider account. R2 ships a **generic HTTP provider adapter** (configurable request template, signed callbacks for delivery status) so any provider can be connected without a vendor SDK, plus at most one vendor adapter chosen by the owner after its licence and terms are verified.
- **Cost and regulation:** the organization operator bears provider cost and is responsible for country regulations (sender id, opt-in). Synvro supplies the controls: country and prefix allow-list, premium-rate blocking, quotas and the daily cost ceiling.
