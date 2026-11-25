# Feature Specification (OUTLINE): Social login providers (OAuth 2.0 framework and presets)

**Spec ID**: `022-social-login-providers` · **Release**: R1.1 · **Status**: Outline (not yet specified) · **BRS sources**: BRS-v1.1 A-18 (Casdoor-parity extension); §5.12 · **Depends on**: 014, 004, 009, 003

> Outline only. Expand into a full spec (stories, EARS requirements, Given/When/Then scenarios) before the release it belongs to starts. Excluded from completeness checks until Status changes.

## Candidate requirements
- A provider framework for non-OIDC OAuth 2.0 identity providers (authorization URL, token and user-info endpoints, field mapping), on top of the OIDC federation of spec 014.
- Presets: GitHub, GitLab, Apple, Facebook, LinkedIn, Discord, Slack, Twitter/X, WeChat and other regional providers, each shipped as data (endpoints, scopes, claim map), enabled per organization.
- Per-organization client credentials stored as secrets (never logged or returned); account linking by verified email with explicit confirmation; unlink with last-credential protection.
- Server-side calls to provider endpoints go through the egress allow-list (AB-16); only HTTPS; exact-match redirect URIs, no wildcards.
- Sign-in buttons per application, ordered and localised; sign-up through a provider follows the organization signup policy.

## Open questions
- [NEEDS CLARIFICATION: Which presets ship in R1.1 versus on request; provider-specific quirks (Apple client secret as a signed JWT, WeChat unionid).]
- [NEEDS CLARIFICATION: Provider library: write own thin adapters, or adopt an MIT/Apache-2.0 provider package after a licence check (inventory entry first).]
