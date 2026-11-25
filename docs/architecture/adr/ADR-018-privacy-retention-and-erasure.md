# ADR-018: Privacy, retention and erasure

- **Status:** Accepted (2026-11-20, on the owner's instruction to make the spec pack implementation-ready)
- **Date:** 2026-11-19
- **Deciders:** project owner

## Context
Deleted users vs audit retention vs GDPR erasure (finding F-10).

## Options considered
Hard delete everything vs anonymise.

## Decision
On deletion, PII is removed or irreversibly pseudonymised; a tombstone with the user id remains; audit rows reference the id, not PII; retention classes (BRS §9.3) have defaults and floors; legal hold overrides deletion. Data-subject export covers profile, consents, sessions and activity.

## Consequences
Some analytics linkage is lost on deletion by design.
