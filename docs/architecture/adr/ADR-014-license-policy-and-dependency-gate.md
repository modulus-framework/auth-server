# ADR-014: License policy and dependency gate

- **Status:** Accepted (BRS §2)
- **Date:** 2026-11-19
- **Deciders:** project owner (pending review)

## Context
BRS §2 requires zero licence cost and reviewed licences; some listed components have multiple editions (Redis, Grafana).

## Options considered
Manual review vs automated gate.

## Decision
Allow-list (MIT, Apache-2.0, BSD-2/3, ISC, PostgreSQL, MPL-2.0 unmodified) enforced in CI with a CycloneDX SBOM. Anything else needs an ADR. AGPL/GPL components only as separate unmodified services. Inventory file lists exact version and verification status.

## Consequences
Slight friction when adding dependencies; prevents a late licensing surprise.
