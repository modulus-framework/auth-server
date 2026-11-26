# AGENTS.md — Synvro Identity

Instructions for coding agents other than Claude Code (for example Codex). **`CLAUDE.md` is the canonical copy of the project rules;** this file repeats what you need and adds the split of work between agents. If the two disagree, `CLAUDE.md` and the documents it points to win.

Synvro Identity is a self-hosted, multi-organization IAM platform (.NET 10 / ASP.NET Core, OpenIddict, PostgreSQL, Valkey, OpenBao, React + TypeScript). It is **spec-driven**: nothing is implemented without an accepted spec and plan, and nothing is invented that the spec does not say.

## Read first
| Need | Read |
|---|---|
| Rules that cannot be broken | `.specify/memory/constitution.md` |
| What is ready and what is conditional | `docs/requirements/implementation-readiness.md` |
| System design and build order | `docs/architecture/system-design.md` |
| One module's behaviour, plan, tasks | `specs/NNN-slug/{spec,plan,tasks}.md` |
| HTTP contracts | `specs/NNN-slug/contracts/openapi.yaml` (+ `docs/architecture/api/openapi-common.yaml`) |
| Permissions | `specs/013-authorization/contracts/permission-catalogue.md` |
| Threats and abuse cases | `docs/architecture/threat-model.md` |
| Dependency and licence rules | `docs/compliance/license-policy.md`, `docs/compliance/dependency-inventory.md` |

## Rules (short form)
- Never take `organization_id` from a request body. Organization isolation fails closed.
- Deny by default. No wildcards in redirect URIs, CORS or scopes.
- Never log, return, store in browser storage or audit secrets, tokens, recovery codes or key material.
- **Test before implementation.** Tests carry the requirement id (`FR-…`) and scenario id (`AS-…`). One task at a time; the build stays green after each.
- **Add a dependency only after** it has a row in `docs/compliance/dependency-inventory.md` and its licence is on the allow-list (MIT, MIT-0, Apache-2.0, BSD-2/3, ISC, PostgreSQL, 0BSD, Unlicense/CC0/CC0-1.0, Python-2.0, BlueOak-1.0.0, MPL-2.0 unmodified). This applies to npm packages as well as NuGet. No "Verified" status without reading the licence text of the exact version. Owner-approved web stack: React, Vite, Radix, Tailwind, TanStack Table, openapi-typescript/openapi-fetch, MSW, Vitest, Playwright, axe-core (see the inventory).
- Use state names from `docs/architecture/state-machines.md` verbatim.
- If the spec is silent, do not guess: record it as `[NEEDS CLARIFICATION]` in the module spec's section 9 and ask the owner.
- Errors are RFC 9457 problem details with a stable `code`. Dates ISO-8601 UTC. UUIDv7 identifiers.
- Product licence is MIT (ADR-015). Do not add files under other licences.

## Who owns what (parallel work)
Work is split by directory so that agents do not overwrite each other. **Stay inside your area; ask before touching another.**

| Area | Owner | Notes |
|---|---|---|
| `web/` (Console, Account Portal, shared client) | **Web agent**, if one is working; since 2026-11-25 the backend agent also works here at the owner's request | Specs 017 and 018. Start with `web/README.md` |
| `src/`, `tests/`, `tools/`, `deploy/`, `.github/` | **Backend agent** (Claude Code) | .NET solution, hosts, CI |
| `specs/`, `docs/` | Shared, **by request only** | Contract changes are described in a message or a change request and applied by the backend agent, so each side sees them in review |
| `specs/*/contracts/openapi.yaml` | Backend agent | The web agent proposes changes; it never edits them silently |

Use one git branch or worktree per agent (`git worktree add ../synvro-web web/…`). Never commit secrets, `.env` files or generated build output.

## Commands
```
dotnet build Synvro.slnx          # warnings are errors; NuGet audit fails on high or critical advisories
dotnet test Synvro.slnx           # all backend tests
dotnet run --project tools/Synvro.Gates -- license              # licence gate
dotnet run --project tools/Synvro.Gates -- openapi-diff-dir <baseSpecs> specs   # breaking-change check
```
Current state and what may be worked on: `docs/requirements/implementation-status.md` and `security-integration-gaps.md`. **No new major feature starts before the listed gaps are handled (owner, 2026-11-25).** Accepted contract changes, including follow-ups for the web agent, are in `docs/architecture/api/contract-changes.md`.
Web commands are in `web/README.md` ("Commands").

## Definition of done (every task)
Failing test first and now passing; no new analyzer or lint warnings; no secrets in logs or storage; dependency rule respected; contracts unchanged or changed through the owner; the task ticked in the module's `tasks.md`; anything the spec was silent about listed, not assumed.
