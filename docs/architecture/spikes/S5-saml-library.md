# Spike S5 — SAML library selection (R3)

**Blocks:** ADR-017 · spec 200 · **Time-box:** 5 working days · **Status:** Deferred until R2 completes

## Question
Which open-source .NET SAML implementation can provide both IdP and SP roles under a licence compatible with BRS §2, with acceptable security maintenance?

## Candidates (to evaluate; none is assumed suitable)
ITfoxtec.Identity.Saml2; Sustainsys.Saml2; a thin custom implementation on `System.Security.Cryptography.Xml`; any other library surfaced by the review.

## Evaluation matrix (per candidate, per exact version)
| Item | Evidence required |
|---|---|
| Licence text and edition | Copy of the licence; note any commercial edition, IdP-only restrictions or feature gating |
| Capability | IdP, SP, signed/encrypted assertions, SLO, metadata, artifact binding, NameID formats |
| Security | CVE history, XML signature wrapping tests, XXE protection, algorithm allow-list, replay protection |
| Maintenance | Release cadence, open security issues, bus factor |
| Integration | Fit with organization-scoped keys (OpenBao) and our session model |

## Exit
ADR-017 states the chosen option or the decision to implement a minimal profile ourselves, with a test plan including SAML conformance and signature-wrapping suites.
