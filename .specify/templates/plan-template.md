# Implementation Plan: [MODULE NAME]

**Spec**: `specs/NNN-slug/spec.md` · **Status**: Draft | Accepted · **Last updated**: YYYY-MM-DD

## 1. Technical context
Language/runtime, key libraries (with approved license entries), storage, test frameworks, target environment.

## 2. Constitution check
| Principle | Compliant? | How / Exception (owner, expiry) |
|---|---|---|
| I Organization isolation | | |
| II Deny by default | | |
| III OpenIddict boundary | | |
| IV Secrets | | |
| V Audit atomicity | | |
| VI Tests first | | |
| VII Contract-first | | |
| VIII Module boundaries | | |
| IX License gate | | |
| X Simplicity | | |
| XI Fail safe | | |
| XII Observable | | |

## 3. Module boundary
- Owned schema:
- Public contracts (commands/queries/services):
- Integration events published / consumed:
- Allowed dependencies (Contracts of):

## 4. Data model & migrations
Reference `data-model.md`. Migration order, expand/contract notes, RLS policies, indexes.

## 5. Key design decisions
Algorithms, state machines (reference `docs/architecture/state-machines.md`), concurrency, idempotency.

## 6. Security considerations
Abuse cases handled and their controls; secrets handling; step-up/audit requirements.

## 7. Observability
Metrics, log events, audit events, alerts.

## 8. Failure modes
| Dependency / condition | Behaviour | Test |
|---|---|---|

## 9. Rollout & rollback
Feature flags, migration safety, backwards compatibility.

## 10. Test strategy
Mapping of scenarios (AS-…) to unit / integration / contract / e2e / conformance tests.

## 11. Complexity & exceptions
