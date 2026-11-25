# Feature Specification (OUTLINE): RADIUS authenticator

**Spec ID**: `109-radius-authenticator` · **Release**: R2 · **Status**: Outline (not yet specified) · **BRS sources**: BRS-v1.1 A-18 (Casdoor-parity extension); §5.5 · **Depends on**: 010, 106, 009

> Outline only. Expand into a full spec (stories, EARS requirements, Given/When/Then scenarios) before the release it belongs to starts. Excluded from completeness checks until Status changes.

## Candidate requirements
- Per-organization RADIUS server settings (host, port, shared secret as secret, timeout, retries) used as a password or second-factor authenticator behind the FR-MFA-008 contract.
- Access-Challenge handling for OTP and push-style replies; failover between configured servers; network egress allow-list.
- Failures fail closed; no fallback to a weaker method; rate limits apply as for other authenticators.

## Open questions
- [NEEDS CLARIFICATION: RADIUS client library or own implementation (the protocol is small, but shared-secret and MD5 use needs a security review).]
- [NEEDS CLARIFICATION: Transport: plain UDP only, or RadSec (TLS) required by default.]
