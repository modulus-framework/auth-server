# ADR-007: Frontend topology

- **Status:** Accepted 2026-11-21, option (b) (spike S4: E1 server side, E2, E4, E5 pass, E3 sizes measured; results in specs/009-authentication-flows/research.md; browser-level checks listed as residual)
- **Date:** 2026-11-19
- **Deciders:** project owner

## Context
BRS §8 demands three experiences. Tokens in the browser and tenant-controlled pages are the main XSS exposure.

## Options considered
(a) Everything as SPAs holding tokens. (b) Console and Account Portal as SPAs behind a backend-for-frontend (cookie session, no tokens in browser); authentication pages server-rendered.

## Decision
Option (b). Auth/consent/recovery pages are server-rendered with strict nonce-based CSP and theme tokens via CSS variables only. Console and Account Portal are React+TS static assets; a BFF performs the OIDC code flow and proxies API calls with antiforgery and Origin checks.

## Decisions from spike S4
- **Template engine: Fluid** (MIT, Liquid-style as the security baseline specifies, limits built in, HTML-encodes by default), shared by email (003), authentication pages (009) and branding (019). Templates receive only a whitelist-converted model (strings, numbers, booleans, dates, dictionaries, lists): neither Fluid nor Scriban can hide members or `ToString` of a domain object, so domain objects are rejected before rendering. Filters are an explicit allow-list; no includes; limits on steps, recursion, output and collection size.
- **Theme tokens** are typed and validated, and the stylesheet is generated from validated values only; no tenant text is concatenated into CSS.
- **Device-proof script** (ADR-019) is a same-origin first-party file under the nonce CSP, with no inline code or eval-like constructs; the login form works without JavaScript.
- **BFF:** `__Host-` session cookie, tokens only on the server, shared session store with a refresh lease so one instance refreshes, antiforgery header plus `Origin` and `Sec-Fetch-Site` checks, sessions bound to the host. A small hand-written forwarder (no YARP).
- **Catalogs:** flat JSON per locale shared by server pages and SPAs; negotiation order user, `Accept-Language`, organization default, `en`.
- **Account Portal client:** a confidential first-party client per organization, created by the provisioning saga (spec 001), secret in OpenBao.
- **Residual (needs a real browser):** CSP violations, WebCrypto device key, keyboard and screen-reader pass, contrast, throttled time to interactive, password managers, back/forward behaviour.

## Consequences
Two UI technologies, but the highest-risk pages have the smallest attack surface. Theming is limited by design (BRS §5.19).
