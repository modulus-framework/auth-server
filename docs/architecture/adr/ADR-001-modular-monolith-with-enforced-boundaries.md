# ADR-001: Modular monolith with enforced boundaries

- **Status:** Accepted (BRS §7.1)
- **Date:** 2026-11-19
- **Deciders:** project owner (pending review)

## Context
BRS §7.1 mandates a modular monolith that can later be split. Without enforcement, modules in one process drift into a ball of mud.

## Options considered
(a) Single project with folders. (b) One assembly per module layer with Contracts/Domain/Application/Infrastructure/Api split and architecture tests. (c) Microservices now.

## Decision
Option (b). Each module has five projects (see architecture/modules-and-boundaries.md). A module may reference only another module's Contracts. Each module owns a PostgreSQL schema and its own migration history. Cross-module effects use integration events via the transactional outbox. Rules are enforced by ArchUnitNET/NetArchTest in CI.

## Consequences
Extraction to a service later means replacing in-process contract calls and the in-process bus with network equivalents; schemas already separate. Cost: more projects and some boilerplate, mitigated by a module template.
