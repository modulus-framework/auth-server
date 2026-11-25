# Contract change record

Intentional changes to `specs/*/contracts/openapi.yaml` that the owner has accepted. The breaking-change gate (`tools/Synvro.Gates openapi-diff-dir`) is never suppressed: CI compares a pull request with its base branch, and an accepted breaking change is recorded here with the gate's output.

## 2026-11-25: module 001, `OrganizationCreate.hostname` renamed to `primaryHostname` (breaking)
- **Accepted by:** owner, 2026-11-25. `primaryHostname` is the canonical name; it leaves room for additional hostnames.
- **Contract version:** `1.0.0-draft` to `1.0.0-draft.2`.
- **Gate output** (previous schema against the current one):
  `POST /admin/v1/organizations request: property 'primaryHostname' became required.`
- **Compatibility:** none provided. The server only ever read `primaryHostname`; a request with only `hostname` got 422, so no working client can depend on the old name. The API is a pre-release draft.
- **Follow-up for the web agent (`web/` is theirs, see `AGENTS.md`):** `web/shared/src/api/schema-admin-organizations.ts` and `web/shared/contracts/bundled-admin-organizations.yaml` still say `hostname`; regenerate them. No screen sends the field today.
- **Note:** the Git baseline already contains the new name, so the previous schema is not in history.

## 2026-11-25: module 003, contract corrected to the implementation
- **Accepted by:** owner, 2026-11-25. The OpenAPI body tests keep requests and responses compatible with this file.
- **Contract version:** `1.0.0-draft` to `1.0.0-draft.2`.
- **Changes:** the preview request uses `TemplateWrite` (`PreviewRequest` removed); no `warnings`; `username`, `passwordRef`, `fromName`, `bodyText` nullable; template responses have `isSystem` and `updatedAt` (nullable, not required).
- **Gate output:** not available; the earlier file predates version control.
