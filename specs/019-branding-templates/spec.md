# Feature Specification: Branding and templates

**Spec ID**: `019-branding-templates`  
**Release**: R1.1  
**Status**: Accepted, implementation-ready  
**BRS sources**: §5.19, RLM-008  
**Depends on**: 001, 003  
**Last updated**: 2026-11-20

> Behaviour and constraints only; implementation lives in `plan.md`. Terms follow `docs/requirements/glossary.md`; state names follow `docs/architecture/state-machines.md`.

## 1. Purpose and boundary
Safe per-organization theming of authentication pages and emails: tokens, assets, localised messages and sandboxed template editing without tenant JavaScript.

- **Owns:** branding (theme settings, assets). Email template text stays in 003 (`notify`); 019 edits it only through 003 Contracts (`ITemplateStore`).
- **Does not own:** anything assigned to another module in `docs/architecture/modules-and-boundaries.md`.

## 2. User stories
### US1 — Brand my login page (P1)
As an organization administrator, I want my logo, colours and messages on the login and email templates so that users recognise us.
**Independent test:** demonstrable on its own via `quickstart.md` step 1.

## 3. Functional requirements
Format: `FR-id` — requirement `⇢ BRS reference`.

- **FR-BRD-001** Theme tokens (colors, font from an allow-list or self-hosted upload, logo, favicon, background), terms/privacy links, messages per locale. ⇢ §5.19 *(also ⇢ RLM-008)*
- **FR-BRD-002** Email template editing with preview, sandboxed rendering, sanitizer, per-organization asset storage (path-scoped, content-type validated, size capped). ⇢ AB-12
- **FR-BRD-003** No tenant JavaScript, ever. CSP is not relaxable per organization. ⇢ §5.19 *(also ⇢ SEC-009)*

## 4. Acceptance scenarios (Given / When / Then)
Every FR is referenced by at least one scenario (enforced by `scripts/check-spec-completeness.ps1`). Each becomes an automated test, tagged with its FR id, before implementation (Constitution VI).

- AS-BRD-01 [FR-BRD-001] Given theme tokens and a logo, when the login page renders, then colours apply through CSS variables only and the font is from the allow-list or a self-hosted upload.
- AS-BRD-02 [FR-BRD-002] Given an uploaded SVG containing script or an image with a spoofed content type, when processed, then it is sanitised or rejected; assets are served path-scoped per organization and another organization's asset URL returns 404.
- AS-BRD-03 [FR-BRD-003] Given any organization configuration, when auth pages are served, then no tenant-provided script runs and the CSP header cannot be relaxed per organization.

## 5. Non-functional requirements
Applicable (see `docs/requirements/nfr-catalogue.md`): NFR-SEC-001, NFR-SEC-003, NFR-SEC-004, NFR-OBS-001, NFR-MAINT-001.

## 6. Security and abuse cases
| Abuse case | Description | Primary controls |
|---|---|---|
| AB-12 | Stored XSS via tenant branding/templates/profile fields | Sandboxed templates, sanitizer, strict CSP, no tenant JS |
| AB-16 | SSRF through federation discovery, webhooks, logo URLs | Egress allow-list/deny private ranges, DNS-rebinding-safe fetcher, size/time caps |

## 7. Edge cases and design notes
- See scenarios above; add edge cases found during clarification.

## 8. Out of scope
- Capabilities assigned to other modules, and R2/R3 items listed in `docs/requirements/release-roadmap.md`.

## 9. Open questions
- None at drafting time.

## 10. BRS coverage
| FR | BRS reference |
|---|---|
| FR-BRD-001 | §5.19; RLM-008 |
| FR-BRD-002 | AB-12 |
| FR-BRD-003 | §5.19; SEC-009 |

## Planned extension (R1.1), not yet specified
- **Storage provider interface.** A storage provider interface (local disk, S3-compatible) for branding assets and avatars, with per-organization prefixes, size and type limits, and no public listing (BRS-v1.1 A-18).
