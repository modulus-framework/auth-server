# Feature Specification (OUTLINE): MCP/agent OAuth and dynamic client registration

**Spec ID**: `110-mcp-oauth-dynamic-client-registration` · **Release**: R2 · **Status**: Outline (not yet specified) · **BRS sources**: BRS-v1.1 A-18 (Casdoor-parity extension); §5.9 · **Depends on**: 007, 008, 013, 015

> Outline only. Expand into a full spec (stories, EARS requirements, Given/When/Then scenarios) before the release it belongs to starts. Excluded from completeness checks until Status changes.

## Candidate requirements
- OAuth 2.1-style authorization for MCP servers and AI agents: protected-resource metadata, authorization-server metadata, PKCE (S256 only), resource indicators (RFC 8707).
- Dynamic client registration (RFC 7591) per organization, off by default, with an allow-list of redirect URI patterns (exact match, no wildcards), initial access tokens, quotas, expiry of unused clients, and full audit.
- Scopes for tool access mapped to resources; consent and step-up rules as for any client; revocation of an agent client revokes its tokens.

## Open questions
- [NEEDS CLARIFICATION: Depends on the S1 result (which OpenIddict extension points exist for registration and metadata).]
- [NEEDS CLARIFICATION: Policy for public clients registered dynamically (default deny).]
