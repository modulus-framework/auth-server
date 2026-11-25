# ADR-015: Synvro's own licence

- **Status:** Accepted (owner decision D1, 2026-11-20)
- **Date:** 2026-11-19 (decided 2026-11-20)
- **Deciders:** project owner

## Context
The BRS says 100% open-source implementation but does not state the licence of Synvro itself.

## Options considered
(a) Apache-2.0 (permissive, patent grant). (b) MIT. (c) AGPL-3.0 (network copyleft, protects against closed SaaS forks). (d) Source-available.

## Decision
**MIT.** It applies to the platform and to Synvro-authored SDKs (including the planned iOS and Android push SDKs, spec 105), the reference sample app, and documentation code samples, unless a file states otherwise.

## Consequences
- Maximum adoption and simple reuse. Anyone, including a vendor, may run Synvro as a closed hosted service or fork it without publishing changes; the project accepts that trade-off (this was the reason the AGPL option existed).
- MIT carries no express patent grant (Apache-2.0 would). Contributions should come with the same MIT terms; a contributor agreement or a Developer Certificate of Origin sign-off is recommended and should be decided before external contributions are accepted.
- Compatible with every licence on the allow-list (`docs/compliance/license-policy.md`): MIT, Apache-2.0, BSD, ISC, PostgreSQL, and MPL-2.0 used unmodified. Copyleft components (Grafana AGPL, HAProxy GPL, k6 AGPL) stay separate, unmodified services or tools, as before.
- Distributing binaries or images requires carrying the notices of dependencies (MIT and BSD copyright notices, Apache-2.0 NOTICE files, MPL-2.0 source availability for unmodified files). The CycloneDX SBOM and a generated third-party notices file are part of every release.
- A `LICENSE` file with the copyright holder's name and year must be added to the repository root before the first public release (the holder's name is not recorded in the spec pack).
