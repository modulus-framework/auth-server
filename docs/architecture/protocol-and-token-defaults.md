# Protocol and token defaults

> **Status:** Baseline · **Last updated:** 2026-11-19 · **Source:** spec-pack-plan.md, Part F6
> Values marked *(proposed)* are recommended defaults awaiting owner confirmation (see `docs/requirements/open-questions.md`).

| Item | Default **(proposed)** | Ceiling (platform policy) |
|---|---|---|
| Access token | JWT, 10 min, `ES256` | 60 min |
| ID token | 10 min | 60 min |
| Refresh token | 14 d sliding, 90 d absolute, rotation on, reuse detection on | 1 y absolute |
| Auth code | 60 s, single use, PKCE `S256` mandatory; a confidential web application may be registered without it | 5 min |
| Device code | 10 min, polling interval 5 s | 15 min |
| Signing algs | ES256 (default), RS256 (per application, ID and logout tokens), EdDSA (opt-in, not built) | `none`/HS* never for asymmetric clients |
| Encryption | Optional JWE for ID/access tokens per app (`ECDH-ES`+`A256GCM`) | none |
| Grants | `authorization_code`, `client_credentials`, `refresh_token`, `device_code`(R1.1) | implicit and ROPC **blocked by policy and by code** |
| Redirect URI | Exact string match (loopback ports allowed for native per RFC 8252) | no wildcards |
| `iss` | `https://<organization-host>/` unique per organization; discovery at `<issuer>/.well-known/openid-configuration` | |
| Audience | One `aud` per resource via `resource` indicator (RFC 8707), validated in resource servers | |
| Sensitive resources | Reference tokens, introspected | |
| Consent | First-party apps can skip; third-party always prompt; remembered with expiry | |

Reuse/replay controls: `jti` tracked for refresh and code only. DPoP (RFC 9449) is listed as an R2 candidate and not committed.
