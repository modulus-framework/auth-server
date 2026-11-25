# ADR-011: Eventing and background jobs

- **Status:** Accepted (2026-11-20, on the owner's instruction to make the spec pack implementation-ready)
- **Date:** 2026-11-19
- **Deciders:** project owner

## Context
Side effects (email, webhooks, audit fan-out, key rotation, retention) must be reliable and tenant-aware.

## Options considered
(a) Direct calls. (b) Transactional outbox with in-process dispatcher and worker host; Quartz.NET for schedules. (c) Message broker.

## Decision
Option (b). Outbox rows carry organization_id and correlation id; dispatcher is idempotent; jobs without organization context are rejected. No broker in R1.

## Consequences
At-least-once delivery means consumers are idempotent. A broker can replace the dispatcher later.
