# Feature Specification: [MODULE NAME]

**Spec ID**: `NNN-module-slug`  
**Release**: R1 | R1.1 | R2 | R3  
**Status**: Draft | Clarified | Plan-accepted | Implemented | Verified  
**BRS sources**: [IDs / sections]  
**Depends on**: [spec ids]  
**Owner**: [name]

> Rules: no implementation detail (no frameworks, class names, SQL) in this file. Describe behaviour and constraints. Mark anything unclear as `[NEEDS CLARIFICATION: question]`; all markers must be resolved before `plan.md` is accepted.

## 1. Purpose and boundary
What this module is for, what it owns, what it explicitly does **not** own.

## 2. Actors
Which roles from BRS §3 interact with it.

## 3. User stories (prioritised, each independently testable)
### US1 — [title] (P0)
As a [role], I want [capability] so that [outcome].
**Independent test:** how this story can be demonstrated alone.

## 4. Functional requirements (EARS)
`FR-<MOD>-NNN` — When/While/If … the system shall … `⇢ BRS-ID`

## 5. Acceptance scenarios (Given / When / Then)
`AS-<MOD>-NN [FR-…]` — Given …, when …, then …
Every FR MUST be referenced by at least one scenario; include negative and abuse-case scenarios.

## 6. Non-functional requirements
References to `NFR-…` ids with module-specific targets.

## 7. Security & abuse cases
Cite `AB-xx` ids from `docs/architecture/threat-model.md` and the controls used.

## 8. Edge cases and failure modes

## 9. Out of scope

## 10. Open questions
`[NEEDS CLARIFICATION]` items, each with an owner and due milestone.

## 11. BRS coverage
| BRS ID | FR ID(s) | Notes |
|---|---|---|
