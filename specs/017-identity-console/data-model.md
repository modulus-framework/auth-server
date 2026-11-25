# Data model: Identity Console (React)

Owned schema: **(none; static SPA + BFF)**. Conventions (UUIDv7, `timestamptz` UTC, `organization_id` + RLS on every organization-owned table, `row_version`, expand/contract migrations) are in `docs/architecture/data-architecture.md`.

This module owns no business tables (see its plan for any configuration it stores).
