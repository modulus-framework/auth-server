# ADR-008: Authorization engine

- **Status:** Accepted (2026-11-20, on the owner's instruction to make the spec pack implementation-ready)
- **Date:** 2026-11-19
- **Deciders:** project owner

## Context
BRS §5.10 requires custom RBAC and ABAC with versioning and testing; OPA is optional later.

## Options considered
(a) Embed a scripting language. (b) Typed JSON condition tree with a closed operator set evaluated by a pure engine. (c) OPA now.

## Decision
Option (b) behind an IPolicyEngine seam so OPA can be adopted in R2. Closed operators (eq, in, gte, within, all/any/not…), budgets on depth, size and time, deterministic, deny-by-default, deny overrides allow. Organization guard is outside policy. Drafts are tested against fixtures before publishing.

## Consequences
Limits expressiveness deliberately; unusual rules wait for R2 or OPA. Eliminates code-injection and unbounded-cost classes.
