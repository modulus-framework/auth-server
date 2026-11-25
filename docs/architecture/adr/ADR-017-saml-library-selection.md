# ADR-017: SAML library selection

- **Status:** Deferred (R3 spike)
- **Date:** 2026-11-19
- **Deciders:** project owner (pending review)

## Context
Several .NET SAML libraries are SP-only or dual-licensed in their open editions; BRS §5.13 requires licence and security-maintenance review.

## Options considered
Shortlist to be evaluated: ITfoxtec.Identity.Saml2, Sustainsys.Saml2, others; or a thin custom implementation on System.Security.Cryptography.Xml.

## Decision
Not decided. Spike must deliver: licence text per version, IdP and SP capability matrix, last release and CVE history, signature-wrapping test results.

## Consequences
R3 scope depends on the result.
