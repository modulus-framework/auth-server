# ADR-016: Bootstrap and configuration

- **Status:** Accepted (2026-11-20, on the owner's instruction to make the spec pack implementation-ready)
- **Date:** 2026-11-19
- **Deciders:** project owner

## Context
A fresh installation must be claimable only by its operator; configuration must be reproducible.

## Options considered
Seeded default admin vs one-time setup token vs external provisioning.

## Decision
One-time setup token (hash stored, 15-minute expiry), single owner creation, then setup mode disabled permanently. Layered configuration with fail-fast validation; secrets by OpenBao reference. Organization and platform configuration export/import with schema versions.

## Consequences
No default credentials ever exist.
