# ADR-010: Audit integrity

- **Status:** Accepted (2026-11-20, on the owner's instruction to make the spec pack implementation-ready)
- **Date:** 2026-11-19
- **Deciders:** project owner

## Context
BR-014/025 and SEC-017 require auditable, protected records.

## Options considered
(a) Plain table. (b) Append-only table plus hash chain, DB role without UPDATE/DELETE, daily anchor exports. (c) External immutable store.

## Decision
Option (b); monthly partitions; retention role is separate from the app role; verify endpoint; written in the same transaction as the change.

## Consequences
Detects tampering, does not prevent a DBA with superuser rights; anchors exported off-host mitigate this.
