# Web notes — findings and needs-clarification items

Findings from the web agent. Do not resolve by editing specs here; the backend agent or owner decides.

## 2026-11-21 — initial scaffold (web/shared + web/console shell)

- **Contract bundling dependency**: `specs/*/contracts/openapi.yaml` use external `$ref`s to `docs/architecture/api/openapi-common.yaml`; `openapi-typescript` cannot resolve them. Proposal accepted by owner: add `@redocly/cli` (MIT, build-time only) and run `redocly bundle` before generation. Inventory row added. Bundled copies land in `web/shared/contracts/bundled-*.yaml` — CI must regenerate and diff.
- **Capability ids for navigation (FR-CON-002)**: `visibleRoutes` maps each screen to a permission id verbatim from `specs/013-authorization/contracts/permission-catalogue.md` (e.g. `organization.read`, `user.read`, `platform.stats.read`). *Open question:* the spec says routes come from `GET /admin/v1/me/capabilities` (spec 013 contract) — but `GET /bff/user` also returns `capabilities` (web/README.md). Confirm the two stay identical, or whether the Console must call the admin endpoint after login.
- **Dashboard permission (M7)**: the dashboard is fed by modules 002/020; `platform.stats.read` was chosen as its gate. Confirm when 020 lands.
- **Not yet installed** (installed with the screens that need them, per inventory rows): Tailwind CSS + `@tailwindcss/vite`, Radix primitives, TanStack Table, Playwright, axe-core, MSW browser worker in the apps (handlers already exported from `@synvro/shared/mocks`).
- **BFF not implemented**: `Synvro.Host.Web` BFF endpoints are backend scope (T001 backend part). `web/console` currently fails soft when `/bff/user` is absent; MSW handlers cover local development.
- **Session/i18n placeholders**: nav labels are message-catalog keys (`nav.*`) rendered verbatim until the i18n runtime is wired into screens; the error-code catalog (all known codes) is done.

## 2026-11-21 — M1 screens, Account Portal shell, npm licence gate

- **npm licence gate added** to `tools/Synvro.Gates` (`license-npm`): reads `web/package-lock.json`, enforces the allow-list on every direct and transitive package; first-party workspace links (`@synvro/*`, `link: true`) are skipped. Gate is green after the owner approved MIT-0, Python-2.0, BlueOak-1.0.0 and CC0-1.0 (review log updated). CI should call `dotnet run --project tools/Synvro.Gates -- license-npm` on web PRs.
- **Admin client paths**: generated admin clients (001, 002 contracts) use `/admin/v1/...`; the console rewrites the prefix to `/bff/api/...` at fetch time (`web/console/src/adminClient.ts`). If the BFF proxy contract changes, this rewrite must follow.
- **Tailwind v4 + Radix installed** in console; Tailwind imported (`src/index.css`); Radix packages locked but not yet used by a screen (first destructive-confirmation dialog will).
- **Organizations screen + dashboard** use cursor pagination (`limit`/`cursor`/`nextCursor`) and surface problem titles with correlation ids; error bodies are read from openapi-fetch's parsed `res.error`, not `res.response` (the body is already consumed).
- **Account Portal shell** (018) created: session via `/bff/user`, section nav with the ten R1 sections; passkeys/phone/push deliberately absent.

## 2026-11-21 — Users screen, ConfirmDialog primitive, axe gate

- **Users screen** (M2, module 004 contract bundled into the generator): organization-scoped `/admin/v1/organizations/{organizationId}/users`, organization id from the session only, cursor pagination, empty state, problem-details alert. Organization isolation rule respected in the UI; the server remains the authority.
- **ConfirmDialog** (Radix `alertdialog`): destructive-action primitive — confirm stays disabled until the required text is typed exactly (case-sensitive); value lives in component state only and resets on unmount. Step-up wiring (`x-step-up`) still needs the backend flow; destructive callers will combine this dialog with the step-up handler.
- **axe-core gate** runs in vitest (jsdom) over the console shell and ConfirmDialog with `wcag2a/2aa/21a/21aa` rules; violations fail the build. Note: axe-core in jsdom does not cover visual checks — Playwright + @axe-core/playwright remain the full gate.
- **Gotcha recorded**: `rewriteToBff` is a factory — passing it uninvoked as `fetch` silently breaks openapi-fetch. All admin clients must pass `rewriteToBff(globalThis.fetch.bind(globalThis))`.

## 2026-11-21 — Step-up flow, organization suspend, request-copy pitfall

- **Step-up module** (`@synvro/shared/step-up`): `runWithStepUp` (re-authenticate via BFF login, retry once on `auth.step_up_required`) and `retryOnceOnCsrfInvalid` (refresh `GET /bff/user` for a new token, retry once on `csrf.invalid`). Callers that already consumed the response (openapi-fetch) pass the parsed body as `error`; raw Responses are cloned as a fallback.
- **Organization suspend** composes ConfirmDialog (typed organization slug + required reason per the API) with both retry flows; the dialog stays open across a step-up/CSRF retry and closes on success. Wired into the Organizations screen for `Active` organizations.
- **Session hook** now exposes `refreshSession()` (re-fetches `/bff/user` for a new in-memory CSRF token).
- **Critical pitfall (both SPAs)**: `new Request(url, requestInstance)` in this toolchain does **not** copy the method — every POST silently became GET. All Request copying now rebuilds the init explicitly (`method`, `headers`, `body`, `duplex: "half"` when a body is present). Any new code path that copies Requests must do the same.
- openapi-fetch consumes error response bodies; error handling must use the parsed `res.error`, never `res.response.json()`.

## 2026-11-25: the BFF exists; the Console runs against the real server (written by the backend agent, at the owner's request to complete the web work)
- `GET /bff/user` follows the contract: `organization` is the id; permissions come from `/bff/api/me/capabilities`; the name from `/bff/api/organizations/{id}`. Mocks and tests updated.
- Menu: only built screens (`builtScreens` in `console/src/nav.ts`). Add a route there with its screen.
- CSP: inline styles are blocked except `<style>` elements carrying the page nonce (`__webpack_nonce__` set in `main.tsx` for Radix).
- Real browser check: `web/e2e/console.e2e.mjs`, run through `scripts/compose-console-check.py --browser`.
- Open: the Account Portal has no backend (`/account/v1` is not built), so it was not changed.

## 2026-11-26: copying a Request (replaces the 2026-11-21 pitfall note)
- The earlier advice to pass `body: input.body` with `duplex: "half"` is **wrong**: a browser without `Request.body` (as Firefox) sends no body, and Chromium refuses a streamed upload over HTTP/1.1. Use `rebuildRequest` (`@synvro/shared/api`), which names the method and passes the body as bytes. Test: `shared/test/request-body.test.ts` (a simulation; no real Firefox run).
- A screen that holds form state must not recreate its client when the session re-renders (`getCsrfToken` is a new function each time): see `SettingsScreen`.
- The settings screen offers only settings the server enforces (spec 017, FR-CON-004). Add a field only together with its enforcement.
