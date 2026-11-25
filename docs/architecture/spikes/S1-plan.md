# Spike S1 plan: OpenIddict multi-organization integration

> Executes the charter in [`S1.md`](S1.md). **Blocks:** ADR-003, specs 001, 006, 007, 008. **Time-box:** 5 working days, one developer. **Status:** Planned (not started). Results go to [`specs/007-oidc-protocol/research.md`](../../../specs/007-oidc-protocol/research.md).
> Statements about what OpenIddict does are **hypotheses to verify against the exact release used**; nothing here has been run. Values marked *(proposed)* are spike defaults.

## 1. Goal and decision rule
Decide between ADR-003 option (a) (custom event handlers and organization-aware stores on a single OpenIddict instance) and option (b) (an OpenIddict service container per organization). Option (c), a self-built protocol layer, is out (BRS §1) and is only recorded as a last resort.

- **Choose (a)** if E1, E2, E3, E4, E5 and E7 pass.
- **Choose (b)** otherwise, with measured memory per organization, creation time, and a bound on active organizations per process (reference capacity: 100 organizations, NFR-SCAL-001).
- **Stop-the-line rule:** any E2 failure (a token from organization A accepted by organization B) or E3 failure (client or code from one organization usable in another) cannot be closed by documentation or a workaround in a later module. It forces a different option or escalation to the owner.
- E6 is not a pass/fail gate. It produces the feature decisions that ADR-003 and spec 007 need (include in R1, R1.1, R2, or drop).

## 2. Hypotheses and risks to test (what could break option (a))
1. **Per-request issuer.** The issuer is normally configured once in server options. Find out whether it can be supplied per request from `IOrganizationContext` through an event handler (for example at request-context time) and used consistently by every endpoint: discovery, JWKS, token `iss`, ID token, introspection response, `iss` authorization-response parameter and end-session.
2. **Per-request signing and encryption credentials.** Credentials live in server options. Test the candidates in order: (i) a handler that selects credentials per organization at signing time, (ii) an organization-aware `IOptionsMonitor<OpenIddictServerOptions>`, (iii) replacing the specific handlers that read credentials. Record which works without forking OpenIddict. Access tokens must be signed JWTs, not encrypted blobs, so resource servers can validate through JWKS: check the option that disables access-token encryption and that ES256 is available.
3. **Entity caching.** OpenIddict managers can cache applications, authorizations, scopes and tokens by identifier or `client_id`. A cache keyed without the organization is a cross-organization contamination path. Verify whether caching exists in the release used, how it is keyed, and whether disabling it is possible and affordable.
4. **Uniqueness.** The default stores enforce a unique `client_id` globally. We need uniqueness per `(organization_id, client_id)` (BRS-v1.1 A-03), which means customising the EF model and keys of the custom entity types.
5. **Background work has no request.** Token pruning and other jobs run outside a request, so there is no organization context. They must run per organization (or in `PlatformScope`, spike S3) and be rejected without an organization (Constitution I).
6. **Validation side.** The built-in validation caches the discovery document and keys per issuer. The resource-server helper (FR-OID-009) must validate against an allow-list of issuers and never accept an issuer that is not expected.
7. **Static state.** Anything static or singleton that holds per-organization data (options, caches, key sets, configuration managers) is a defect under option (a).

## 3. Prototype layout and prerequisites
- Throwaway code in `spikes/s1/` (not shipped). The prototype mirrors the real layout so the boundary rule can be tested: OpenIddict packages are referenced only from a project named like `Synvro.Modules.Protocol.Infrastructure`; everything else sees contracts.
- Minimal host with two or more organizations on different hosts (`a.auth.localhost`, `b.auth.localhost`; dev hostnames per owner decision D5). A stub `IOrganizationContext` resolved from `Host` stands in for module 001.
- PostgreSQL via Testcontainers. If spike S3 has produced the organization-setting transaction hook, reuse it for the stores; otherwise use the EF filter only and note it.
- Per-organization signing keys are **in-memory test keys** (ES256, plus RS256). Hardware or OpenBao-backed signing (Transit) is spike S2; S1 only needs the credential-resolution mechanism to be compatible with it. S1's finding on question 2 above feeds S2 experiment E1.
- Dependencies: OpenIddict (server, EF Core stores, validation, Quartz integration if used for pruning), EF Core, Npgsql, xUnit, Testcontainers. All have inventory entries; the spike records the exact versions, confirms the Apache-2.0 licence text for each package, and notes project maintenance status for the risk register. A plain .NET load harness (k6 optional, tool only) generates load.

## 4. Schedule (5 days) and gates
| Day | Work | Output |
|---|---|---|
| 1 | Read the release notes and source for the hypotheses in section 2; skeleton host; **E6 desk research** (which features exist); first per-request issuer and credentials spike (E1) | Feature matrix draft; E1 working or blocked |
| 2 | Finish E1; E2; E3 (including the cache check) | **Gate G1 (end of day 2):** if option (a) cannot resolve issuer and credentials per request without forking OpenIddict, switch to option (b) from day 3 |
| 3 | E5 (custom entity types, uniqueness, filters, pruning job); E4 (rotation under load) | E5, E4 results |
| 4 | E7 load test for the chosen option; supporting checks (section 6) | Latency and memory numbers |
| 5 | If (b) was chosen or (a) is marginal: measure option (b) (memory per organization, creation time); write results, ADR-003 decision, list of custom extensions | Decision and deliverables |

Stop rule: at the end of day 5 write down anything unfinished as an explicit open item; do not extend the time-box without the owner.

## 5. Experiments in detail
### E1: Two organizations, different hosts, discovery and JWKS
- **Method:** run organizations A and B on distinct hosts. Fire 100+ concurrent mixed requests for `/.well-known/openid-configuration` and `/connect/jwks`, randomly across both hosts, for several minutes. Assert on every response: `issuer` equals the request host's organization issuer; every endpoint URL in the document uses that host; `jwks_uri` differs per organization; the JWKS contains only that organization's keys; `kid` values do not collide across organizations.
- **Also:** an unknown host returns 421 and never a default organization (AB-01); a request with a spoofed forwarded host from an untrusted peer does not change the organization.
- **Pass:** no contamination in any response under concurrency.

### E2: Cross-organization token replay
- **Method:** mint access, ID and refresh tokens in A; present each to B: validation, `/connect/introspect`, `/connect/userinfo`, `/connect/revocation`. Also mint with a deliberately identical `kid` string in both organizations and with an identical `client_id` and audience.
- **Pass:** every presentation is rejected on `iss` and on signature (`active=false` / 401); rejection is not caused only by `kid` mismatch (use the identical-`kid` case to prove it).

### E3: Same `client_id` in both organizations
- **Method:** register `client-1` in both organizations with different secrets, redirect URIs and scopes. Check: client authentication with A's secret at B fails; an authorization code issued in A cannot be redeemed at B even with the right `client_id`; a refresh token from A at B fails; consent and authorization rows are independent. **Cache check:** warm the application cache in A, then look up the same `client_id` in B, concurrently, and confirm B always gets B's registration.
- **Pass:** registrations are independent and no cache serves another organization's entity.

### E4: Per-organization signing key rotation under load
- **Method:** sustain 200 token issuances per second and a validator that polls JWKS with a 5 minute cache (as resource servers will). Rotate organization A's key: generate the new key, publish it in JWKS, activate it after the overlap, retire the old one after the retention window (`docs/architecture/state-machines.md`). Organization B continues undisturbed.
- **Pass:** zero validation failures for tokens within their lifetime across the whole rotation; new tokens carry the new `kid` only after activation; organization B shows no change. Feeds AC-018.

### E5: Organization-carrying stores
- **Method:** custom entity types for applications, authorizations, scopes and tokens with `organization_id`, a composite unique key `(organization_id, client_id)`, and the global filter (plus RLS if S3 is ready). Run every store operation with no organization context and with a wrong one. Run the pruning job and confirm it executes per organization or inside `PlatformScope`, and is rejected without either. Add an architecture test: OpenIddict namespaces appear only in the Protocol infrastructure project, and no store query bypasses the organization filter.
- **Pass:** no operation returns or modifies another organization's rows; none works with no organization context; pruning works and respects organization boundaries.

### E6: Feature matrix against the exact OpenIddict release
Record the release, then for each feature a status (built in, extension point, custom needed, not feasible), a rough effort, and a recommendation (R1, R1.1, R2, drop).

| Feature | Why it matters |
|---|---|
| Device authorization flow | R1.1 (spec 007) |
| Pushed authorization requests (PAR) | BRS-v1.1 A-09 |
| mTLS client authentication | A-09 |
| Token exchange (RFC 8693) | A-09, R2+ |
| Back-channel logout (OP side) | R1 (FR-AUT-004 in spec 009) |
| `iss` authorization-response parameter (RFC 9207) | R1 |
| Introspection and revocation | R1 |
| Reference access tokens | Sensitive resources (ADR-005) |
| `private_key_jwt` client authentication | R1 (FR-APP-002) |
| **R1-critical, also checked:** authorization code with PKCE (S256 only), client credentials, refresh rotation with reuse detection and family revocation, resource indicators (RFC 8707) giving one `aud` per resource, `prompt`/`max_age`/`acr_values`/`login_hint`, `sid` and `auth_time` claims, end-session, signed JWT access tokens with ES256, custom claim mappers |

For each "custom needed" item note whether it is an extension point inside the module or would require patching OpenIddict (which would be unacceptable and counts against option (a)).

### E7: Latency and capacity
- **Method:** with 100 organizations active and the data in PostgreSQL, drive `/connect/token` at 200 requests per second sustained for 5 minutes with a mix (code exchange 40 %, refresh 40 %, client credentials 20 % *(proposed)*). Report p50, p95, p99, error rate, CPU and memory. Signing uses in-memory keys here; the remote-signing share of the budget is measured in S2 (the sum must still fit NFR-PERF-002, p95 < 150 ms).
- **Pass:** p95 < 150 ms at 200 req/s with no errors; memory stable (no growth over the run).
- **For option (b):** also record memory per organization container, creation time on first request, cache eviction behaviour, and the maximum number of active organizations per process at a fixed memory budget.

## 6. Supporting checks
- **Static state audit:** search the prototype for static or singleton holders of per-organization data; run the concurrency tests with organizations created at random times.
- **Organization lifecycle:** suspending an organization (`Suspended`) makes the protocol endpoints refuse requests immediately; confirm the handler path checks the organization status before issuing anything.
- **Failure behaviour:** organization resolution failure or missing credentials returns an error and never falls back to another organization's issuer or keys (fail closed).
- **Resource-server helper:** a validation prototype configured with an issuer allow-list rejects tokens from an unexpected issuer and does not cache keys across issuers (input to FR-OID-009).
- **Logging:** confirm no token, secret or key material is logged by default OpenIddict logging at any level used.

## 7. Results template (copy into `specs/007-oidc-protocol/research.md`)
| Date | Experiment | Setup (OpenIddict, EF Core, Npgsql versions; option under test) | Result (pass/fail, numbers) | Evidence (link) |
|---|---|---|---|---|

Decision record: option chosen and why; the list of custom extensions (each with an owner and size); feature decisions from E6; consequences for modules 001, 006, 007 and 008; residual risks.

## 8. Deliverables and follow-ups
1. `specs/007-oidc-protocol/research.md` filled in; ADR-003 moved to Accepted (or the fallback recorded with its limits).
2. The list of required custom extensions, as issues or spec tasks, plus the supported feature set for R1, R1.1 and R2.
3. Updates: spec 007 (remove the S1 `[NEEDS CLARIFICATION]`, adjust FR-OID-003), BRS-v1.1 A-09, `docs/requirements/open-questions.md`, and the plans of 006 and 008 (credential resolution, store sync) that were waiting on this result.
4. Input handed to S2: the working credential-resolution mechanism and whether the signing path can be asynchronous or remote.
5. Dependency inventory: lock and verify the OpenIddict package versions and licences, and record maintenance status.
