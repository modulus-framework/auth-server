# Feature Specification (OUTLINE): SCIM 2.0 provisioning

**Spec ID**: `101-scim` · **Release**: R2 · **Status**: Outline (not yet specified) · **BRS sources**: §5.16, AC-021, BR-024 · **Depends on**: 004, 005, 013, 015

> Outline only. Expand into a full spec (stories, EARS requirements, Given/When/Then scenarios) before the release it belongs to starts. Excluded from completeness checks until Status changes.

## Candidate requirements
- `/scim/v2` Users, Groups, ServiceProviderConfig, ResourceTypes, Schemas per RFC 7643/7644.
- Filtering, pagination, PATCH, bulk, idempotency by `externalId`, duplicate protection.
- Per-organization bearer credential issued as an OAuth client; attribute and external-id mapping.
- Provisioning events and logs; report in BRS §12.

## Open questions
- [NEEDS CLARIFICATION: Interoperability test targets (Entra ID, Okta developer tenants).]
- [NEEDS CLARIFICATION: Filter grammar parser: custom, needs a fuzz-test plan.]
