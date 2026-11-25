# ADR-016: Bootstrap and configuration

- **Status:** Accepted (2026-11-20, on the owner's instruction to make the spec pack implementation-ready)
- **Date:** 2026-11-19
- **Deciders:** project owner

## Context
A fresh installation must be claimable only by its operator; configuration must be reproducible.

## Options considered
Seeded default admin vs one-time setup token vs external provisioning.

## Decision
One-time setup token (hash stored, 15-minute expiry, later 30: see the amendment), single owner creation, then setup mode disabled permanently. Layered configuration with fail-fast validation; secrets by OpenBao reference. Organization and platform configuration export/import with schema versions.

## Consequences
No default credentials ever exist.

## Amendment (owner decision, 2026-11-25)
Setup creates **no machine credential**: the bootstrap admin client and its secret are removed. Setup provisions the public admin sign-in client `synvro-admin-console` (authorization code with PKCE) with redirect addresses from installation configuration, and is refused without a valid one. It is the only client through which a person may receive the `admin` scope (FR-APP-008). The setup token is valid for 30 minutes and is delivered by file, never logged (FR-PLT-001; implemented 2026-11-25). Why: `docs/requirements/g13-bootstrap-client-review.md`.
