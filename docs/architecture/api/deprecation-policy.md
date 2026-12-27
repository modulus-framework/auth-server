# Deprecation policy of the admin and account APIs (FR-API-001)

**Status:** Proposed 2026-12-27; the notice period is for the owner. Covers `/admin/v1` and `/account/v1`. The protocol endpoints follow their standards, not this.

## What is a breaking change
Removing an operation, a response field or an enum value; changing a type; a response field that may now be null or absent; a new required parameter or request field. The gate (`tools/Synvro.Gates openapi-diff-dir`, on the hand-written contracts and on `generated/openapi.yaml`) finds these. It does not see permissions, sign-in requirements, error codes or headers: a change to one of those that a client can depend on counts as breaking too, and only review catches it.

## Rules
1. Additions (operations, optional parameters, response fields) may come in any release. Clients must ignore fields they do not know.
2. A breaking change does not happen inside `/v1`. It comes as `/v2` of the affected path, with `/v1` kept and deprecated for the notice period.
3. The one exception is a security fix that cannot keep the old behaviour. It may break `/v1` at once; it is recorded in `contract-changes.md` with the reason and named in the release notes.
4. Every accepted breaking change, with the gate's output, is recorded in `contract-changes.md`.

## Deprecating
- Mark the operation `deprecated: true` in its module contract and in the code, so the generated description says so.
- Answer it with `Deprecation` (RFC 9745: the date it became deprecated, as `@<unix seconds>`), `Sunset` (RFC 8594: the date it stops being served) and `Link: <...>; rel="deprecation"` to the note that says what to use instead.
- Name it in the release notes, with both dates.
- Remove it no earlier than the `Sunset` date.

Nothing is deprecated today, so no code sends these headers. It is built with the first deprecation.

## Notice period
[NEEDS CLARIFICATION] How long is a deprecated operation still served? Recommended: at least **12 months** and at least **two releases** after the release that deprecates it, because installations are self-hosted and upgrade when they choose.

## Releases before 1.0
Until the first production release, contracts may change without a `/v2`; each breaking change is still recorded in `contract-changes.md`. [NEEDS CLARIFICATION] Confirm; the alternative is that this policy applies from now.
