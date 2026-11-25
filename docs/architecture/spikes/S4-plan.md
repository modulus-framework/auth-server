# Spike S4 plan: authentication portal topology

> Executes the charter in [`S4.md`](S4.md). **Blocks:** ADR-007, specs 009, 017, 018 (and the template engine shared with 003 and 019). **Time-box:** 3 working days, one developer. **Status:** Planned (not started). Results go to [`specs/009-authentication-flows/research.md`](../../../specs/009-authentication-flows/research.md).
> Nothing here has been run. Numeric thresholds marked *(proposed)* are spike defaults for the owner to confirm.

## 1. Goal and decision rule
Decide the frontend topology for ADR-007: server-rendered authentication pages (login, registration, recovery, consent, enrollment) with the Console and Account Portal as React SPAs behind a backend-for-frontend (BFF) [option (b), the current preference], or everything as SPAs [option (a)].

- **Accept (b)** if E1, E2 and E5 pass and E3 does not show a decisive advantage for (a) on the criteria below.
- **(a) is only chosen** if (b) cannot meet the criteria. It would put tokens in browser code, which the security baseline otherwise avoids, so it needs explicit owner approval.
- **Criteria (from the charter):** attack surface (XSS, token exposure), CSP strictness (nonce only, no inline), WCAG 2.2 AA, theming without tenant JavaScript, localisation and RTL, speed on a slow device, developer effort, testability.

## 2. What this spike must also settle (found while planning)
1. **First-party JavaScript on the auth pages is required.** Device lock (ADR-019) needs a small script on the login page that generates and uses a non-extractable WebCrypto key and signs a server challenge. The CSP forbids tenant script, not first-party script: E1 must prove this script works under the nonce-only CSP with no inline code, and that pages still work with JavaScript disabled when device lock is `off`.
2. **Each organization's Account Portal needs a first-party OIDC client.** The Account Portal is served on each organization host and its BFF must be a confidential client of that organization. Decide how it is created (an automatic registration step in the organization provisioning saga, spec 001, with a client secret or `private_key_jwt` kept in OpenBao) and record it as input to specs 001, 008 and 018. The Console is a client of the Platform Organization only (BRS-v1.1 A-05).
3. **The template engine is shared.** The sandbox chosen in E5 also renders email templates (003, FR-NTF-003) and branding (019). Its decision therefore binds three modules.
4. **Theme values are an injection surface.** Theme tokens (colour, font, logo URLs) reach CSS. E1 includes CSS-injection attacks against the token pipeline.

## 3. Prototype layout and prerequisites
- Throwaway code in `spikes/s4/` (not shipped): an ASP.NET Core host with the server-rendered pages, a BFF endpoint group, a stub OIDC provider (or the S1 prototype if available), and a React and TypeScript SPA built with Vite for E2 and E3.
- Three web instances behind a simple proxy for E2, with a shared session store (PostgreSQL or Valkey) and no sticky sessions.
- Tools: Playwright for end-to-end, axe-core for accessibility (a test tool, weak-copyleft licence to verify), Lighthouse or an equivalent for performance profiles (tool only). A reverse-proxy library such as YARP is one candidate for the BFF forwarder; a small hand-written forwarder is the other. A library needs an inventory entry before use.
- Candidate template engines: Fluid and Scriban (inventory entries exist, licences to verify); the spike may also test one other engine if either fails.

## 4. Schedule (3 days)
| Day | Work | Output |
|---|---|---|
| 1 | E1 (server-rendered login, nonce CSP, theming, device-proof script); E5 (template sandbox) | Pages and sandbox results |
| 2 | E2 (BFF with three instances, CSRF, session handling, refresh across tabs and instances) | BFF results |
| 3 | E3 (SPA-only comparison, kept deliberately small); E4 (i18n and RTL); measurements; decision write-up | Comparison table, ADR-007 decision |

Stop rule: at the end of day 3 record unfinished items as explicit open items; do not extend the time-box without the owner.

## 5. Experiments in detail
### E1: Server-rendered login with nonce CSP and CSS-variable theming
- **Method:** implement login, MFA, consent and an enrollment-request page as server-rendered templates using the CSP in `docs/architecture/security-baseline.md` (`default-src 'none'`, nonce for script and style, `frame-ancestors 'none'`, restricted `form-action`, `base-uri 'none'`). Theme tokens are validated server-side to typed values (colour, size, an allow-listed or self-hosted font) and delivered through CSS custom properties from a same-origin stylesheet, not through inline styles.
- **Attacks to run:** theme token values that attempt to break out of a declaration (`;}`, `url(...)` exfiltration, `@import`, expression-like values), an uploaded logo with script, a malicious tenant message string with HTML or script, and open redirect through `redirect_uri`/`post_logout_redirect_uri` display.
- **Device-proof script:** a first-party, nonce-protected script generates a non-extractable ECDSA P-256 key, stores it, requests a challenge and signs it (flow in ADR-019). Confirm there are no inline handlers or `eval`, the CSP still passes, and the form degrades correctly with JavaScript off.
- **Also:** password-manager compatibility, correct `autocomplete` attributes, `Cache-Control: no-store` on auth pages, back and forward navigation after login.
- **Pass:** axe-core reports no WCAG 2.2 AA violations on every page; manual keyboard and screen-reader pass on login; zero CSP violations in the browser console; every attack above is neutralised; theming works through variables only.

### E2: BFF for Console and Account Portal
- **Method:** the BFF performs the OIDC authorization-code flow with PKCE as a confidential client, keeps tokens server-side, issues a `__Host-` session cookie (`Secure`, `HttpOnly`, `SameSite` as per the baseline), and proxies `/bff/api/*` to the API. Run three instances with no sticky sessions and a shared session store.
- **Cases:** CSRF with a cross-site form post and with a cross-origin `fetch` (antiforgery and `Origin`/`Sec-Fetch-Site` checks), absence of any token or secret in JavaScript-reachable storage, responses and logs, logout (RP-initiated and back-channel from the organization), step-up (`max_age=300`) and re-authentication, access-token refresh with several tabs and instances at once (a single refresh, no refresh-token reuse trip-wire), session expiry mid-use, silent behaviour without iframes (the CSP forbids framing), and the organization-host rule: a Console session never works on a customer organization host and the reverse.
- **Pass:** no token reachable from JavaScript; all CSRF tests rejected; correct behaviour across three instances; concurrent refresh does not trigger `security.refresh_reuse_detected`; BFF logout invalidates the session on every instance.

### E3: SPA-only login prototype (comparison)
- **Method:** a small React login that talks to the authentication API directly, using the best-practice variant for an SPA (no tokens in `localStorage`, strict CSP). Measure the same criteria as E1 and E2.
- **Measure:** time to interactive and JavaScript size on a throttled mobile profile *(proposed: 4× CPU slowdown, slow 4G)* against the server-rendered page; what happens with JavaScript disabled; where tokens would live; XSS impact; password-manager behaviour; effort to reach the same accessibility level.
- **Pass (for comparison only):** produce the table; (a) wins only if it is clearly better without weakening token exposure.

### E4: Internationalisation and RTL
- **Method:** one message catalog format that both the server-rendered pages and the SPAs can read (server-side catalogs exported to the SPAs is the preferred direction), with per-organization overrides for branding messages (FR-BRD-001). Test: pseudo-localisation to find hard-coded strings; a right-to-left language using CSS logical properties; plural, date and number formatting; locale negotiation order (user preference, `Accept-Language`, organization default, `en`); email template locale fallback (`locale → organization default → en`, FR-NTF-003).
- **Pass:** English at R1 with catalogs and RTL-ready layout (NFR-I18N-001); no layout breakage in RTL; no missing-key leaks to users.

### E5: Template sandbox
- **Method:** test the candidate engines for the Liquid-style sandbox in the security baseline: allow-listed variables and filters only; no includes of arbitrary paths; no member access into .NET objects beyond an explicit allow-list (reflection-style traversal such as accessing `GetType()` or static members must be impossible); default HTML encoding; rendering time, output size and loop limits; template size limit at save time (FR-NTF-003, AS-NTF-04).
- **Attacks:** server-side template-injection payloads for each engine, recursion, very large loops, huge output, and variable names outside the allow-list.
- **Pass:** every attack fails safely with a controlled error; an engine that cannot restrict member access to an allow-list is rejected. Record the licence text verified for the chosen engine (inventory row currently "Claimed").

## 6. Supporting checks
- **Data grid for the Console** (open question in spec 017): evaluate one or two accessible table or grid approaches for large lists (headless table plus semantic markup, virtualisation) with axe, keyboard-only use and one screen reader. Radix provides primitives, not a grid, so this is a real gap. Licences to verify before recommending anything.
- **Asset origin:** serve organization logos and fonts from a separate path or origin and confirm the CSP `img-src` and the content-type and size rules (AB-12).
- **Observability:** confirm the BFF and the pages emit the mandatory log fields and never log cookies, tokens or form values.
- **Build and supply chain:** lock file, no postinstall scripts from untrusted packages, SBOM generation for the SPA build.

## 7. Results template (copy into `specs/009-authentication-flows/research.md`)
| Date | Experiment | Setup (framework, library and browser versions) | Result (pass/fail, numbers) | Evidence (link) |
|---|---|---|---|---|

Comparison table for E1/E2 versus E3 on each criterion. Decision record: topology, template engine, i18n catalog format, BFF forwarder approach, first-party client provisioning for the Account Portal, data-grid recommendation, residual risks.

## 8. Deliverables and follow-ups
1. ADR-007 decided with the comparison table; spec 009 and 017 UI technology notes; spec 018 and 001/008 updated for the per-organization Account Portal client.
2. Spec 009: remove the S4 `[NEEDS CLARIFICATION]`; spec 017: settle the component-set and data-grid question; `docs/requirements/open-questions.md` updated.
3. The template engine chosen and its licence verified, as the common engine for 003, 009 and 019.
4. The first-party device-proof script design (input to specs 009 and 011) with its CSP-compatible delivery.
5. Dependency inventory: lock versions and verify licences for the template engine, React, Vite, Radix, Tailwind, Playwright, axe-core and any proxy library.
