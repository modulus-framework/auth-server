# Spike S2 plan: OpenBao key lifecycle (Transit vs KV)

> Executes the charter in [`S2.md`](S2.md). **Blocks:** ADR-006, spec 006 and the signing path of spec 007. **Time-box:** 4 working days, one developer. **Status:** Planned (not started). Results go to [`specs/006-key-lifecycle/research.md`](../../../specs/006-key-lifecycle/research.md).
> Statements about OpenBao behaviour are **hypotheses to verify on the exact release used**; nothing here has been run. Values marked *(proposed)* are spike defaults.

## 1. Goal and decision rule
Choose where private signing keys live and who signs: **Transit** (keys non-exportable, OpenBao signs) or **KV** (key in application memory, application signs), and confirm the custom lifecycle, outage and recovery behaviour.

- **Choose Transit for signing** if E1, E2, E4, E7 and E8 pass and the outage trade-off in section 2 is accepted by the owner.
- **Otherwise use KV for signing keys** (in-memory, short TTL cache) and Transit for data-encryption keys only (the fallback already stated in ADR-006).
- **Any path:** no weaker fallback on failure (Constitution XI): if signing is impossible, issuance stops with 503 and the log never contains a fallback event (`key.fallback` must not exist).

## 2. A conflict to resolve first: the "15 minute cache" rule only fits KV
NFR-AVAIL-002 says: OpenBao down, existing keys are cached for up to 15 minutes, then issuance stops. That describes **KV** mode, where the application holds the key. In **Transit** mode the application never holds the private key, so there is nothing to cache and issuance stops the moment OpenBao is unreachable. Validation of existing tokens is unaffected in both modes (public keys are served from PostgreSQL and JWKS, never fetched from OpenBao at request time; E5 must prove this).

The spike measures both and puts the trade-off to the owner:
| | Transit signing | KV signing |
|---|---|---|
| Private key location | Never leaves OpenBao | In process memory for the cache TTL |
| OpenBao outage | Issuance stops immediately (HA raft ×3 reduces the odds; the single-VPS reference topology has one OpenBao) | Issuance continues up to the TTL (15 min), then stops |
| Memory-dump exposure | None for signing keys | Key readable from a memory dump of the process |
| Hot-path cost | Remote call per token (mitigated by batching) | Local signing |

If Transit is chosen, NFR-AVAIL-002 must be reworded (owner decision under D2) or a hybrid chosen. The spike supplies the numbers; it does not make this call.

## 3. Prototype layout and prerequisites
- Throwaway code in `spikes/s2/` (not shipped). A small .NET host with a `SigningCredentials` implementation per mode (Transit, KV) plus the lifecycle service from `docs/architecture/state-machines.md` (`Generated → Active → Retiring → Retired → Destroyed`, `Revoked`).
- OpenBao in Docker: a dev instance for functional work, and a **raft-backed, Shamir-initialised** instance (5 shares, threshold 3 *(proposed)*) for E5, E7 and E8, because dev mode is unsealed and in-memory and proves nothing about recovery.
- Valkey and PostgreSQL via Testcontainers; three web instances for E6.
- Client: plain `HttpClient` against the OpenBao HTTP API for the spike, so no new dependency is needed. If a client library is wanted later, it needs an inventory entry first (none exists yet).
- Application authentication to OpenBao: AppRole *(proposed)*, with token renewal and re-login on expiry. Failure of renewal must behave like an outage (fail closed).
- The credential-resolution mechanism found in spike S1 is the integration point; if S1 is not done, use a stand-in that the OpenIddict server could later call.

## 4. Schedule (4 days)
| Day | Work | Output |
|---|---|---|
| 1 | OpenBao setup (dev and raft/Shamir); E1 (Transit algorithms and JWS output); E3 (KV path); E8 (isolation model) | Algorithm table; KV prototype; isolation choice |
| 2 | E2 (latency, batching); E4 (rotation lifecycle and JWKS) | Latency numbers; lifecycle working |
| 3 | E5 (outage in both modes); E6 (`kid` revocation propagation); E9 (Data Protection key ring) | Outage and revocation results |
| 4 | E7 (snapshot and Shamir recovery on a clean host); supporting checks; write-up, ADR-006 decision | Decision, runbook edits |

Stop rule: at the end of day 4 write down unfinished items as explicit open items; do not extend the time-box without the owner.

## 5. Experiments in detail
### E1: Transit signing and .NET integration
- **Method:** create Transit keys of each type (ES256 via `ecdsa-p256`, RS256 via `rsa-2048` or larger with PKCS#1 v1.5, EdDSA via `ed25519`), sign and verify through the HTTP API, then implement a custom `SigningCredentials`/crypto provider so the .NET JWT stack produces a valid JWS.
- **Check:** ECDSA signatures from Transit are ASN.1-encoded by default, while JWS ES256 needs the raw `R||S` form. Verify whether the API offers a JWS-style marshaling option in this release; if not, convert in the provider and test against an independent JWT verifier.
- **Also:** public keys retrievable from Transit to build JWKS; algorithm and hash parameters per key.
- **Pass:** tokens signed through Transit verify with a standard JWT library for every algorithm we intend to support (ES256 default, RS256 compat, EdDSA opt-in). Record which algorithms are unavailable.

### E2: Hot-path latency
- **Method:** measure sign latency at 200 tokens per second sustained for 5 minutes, one remote call per token, then with micro-batching (batch signing API, a window of a few milliseconds *(proposed)*), then HTTP connection reuse tuned. Report p50, p95, p99 for the sign call and for `/connect/token` end to end (use S1's baseline).
- **Pass:** `/connect/token` p95 stays under 150 ms at 200 req/s (NFR-PERF-002) with remote signing included. If not, record how much headroom batching buys and what it costs in added latency at low load.

### E3: KV alternative
- **Method:** store keys in KV (versioned), load into memory with a TTL cache, sign locally. Measure: sign latency, memory held per organization (100 organizations), cache refresh behaviour, and the exposure of key material in a process memory dump (demonstrate it can be found). List mitigations (no core dumps, no swap, read-only filesystem, ptrace restrictions) and what they do and do not cover.
- **Pass (as a fallback):** works within NFR-PERF-002 and the exposure is documented honestly for the owner.

### E4: Rotation lifecycle
- **Method:** one Transit key per `kid` (named by organization and `kid`) versus Transit's own key versions: try the first, because the lifecycle states (`Active`, `Retiring`, `Retired`, `Revoked`, `Destroyed`) and per-key deletion are simpler to reason about, and compare. Run generate, activate after the overlap (24 h *(proposed)*, compressed for the test), retire after the retention window, destroy. Check what OpenBao requires to delete a key (deletion must be explicitly allowed) and that destruction is irreversible and audited.
- **Check:** exactly one `Active` key per `(organization, purpose, algorithm)`; JWKS lists `Active` and `Retiring` keys only; concurrent rotation requests do not produce two `Active` keys.
- **Pass:** rotation under load with zero validation failures (shared with S1 E4); lifecycle transitions match `state-machines.md`.

### E5: OpenBao outage
- **Method:** with the raft instance, (a) stop OpenBao, (b) seal it, (c) make it slow (latency injection), under load. Observe both signing modes. Confirm: validation of existing tokens and JWKS serving continue with no OpenBao dependency; issuance behaviour matches section 2; readiness reports OpenBao failing; no `key.fallback` event; after recovery, issuance resumes without a restart; token-renewal failure behaves as an outage.
- **Pass:** behaviour is exactly as documented for each mode, with no silent weakening.

### E6: Emergency revocation propagation
- **Method:** with three web instances, revoke a `kid` and measure the time until each instance rejects tokens of that `kid` and drops it from JWKS: by Valkey pub/sub, and with Valkey stopped (PostgreSQL is the authoritative source per ADR-005 and ADR-009; measure the polling or check-on-use interval needed).
- **Pass:** propagation within the target set by the owner (default ≤ 5 s with Valkey, bounded and documented without it); a revoked key never validates once rejected.

### E7: Recovery
- **Method:** initialise with Shamir (5 shares, threshold 3), create organization keys, sign, take a raft snapshot, then on a **clean host** restore the snapshot, unseal with 3 shares, and verify: identical `kid`s and public keys, old tokens still verify, new signing works with the restored keys, per-organization policies intact. Time the whole procedure against the RTO (NFR-DR-002, 1 h).
- **Pass:** identical keys and signing ability after restore, and a written ceremony that can be drilled quarterly (NFR-DR-003). Note the cost of manual unseal after every restart and record whether auto-unseal is worth a later ADR.

### E8: Per-organization isolation
- **Method:** compare (i) one Transit mount with per-organization key-name prefixes and a policy per organization, (ii) a mount per organization, (iii) a namespace per organization if the release supports namespaces. For each: create 100 organizations, prove an organization's credentials cannot read, sign with, rotate or list another organization's keys, and measure setup cost and policy count.
- **Pass:** an organization-scoped identity cannot touch another organization's keys, with a manageable provisioning step for the organization provisioning saga (spec 001).

### E9: Data Protection key ring
- **Method:** persist the ASP.NET Data Protection key ring in PostgreSQL, encrypted with a Transit key through a custom XML encryptor. Test start-up with OpenBao available, restart during an OpenBao outage, key-ring rotation, and decrypt performance (the ring should be cached in memory after load).
- **Pass:** cookies and antiforgery tokens survive restarts and work across three instances; an instance cannot start without being able to decrypt the ring (fail closed) and the behaviour during an outage is documented.

## 6. Supporting checks
- **Peppers and secrets loaded at start-up** (decision in `docs/architecture/security-baseline.md`): a new instance loads the client-secret pepper(s) from OpenBao, stays not ready if it cannot, and running instances keep verifying during an outage.
- **Audit and logging:** OpenBao audit devices on; confirm no key material or signature input is written to application logs; confirm every key operation produces an application audit event with ids only.
- **Least privilege:** the application identity can sign and read public keys but cannot export, delete or change policies; a separate operator path performs destruction.
- **Metrics:** `key_sign_duration_seconds`, `key_age_seconds`, `key_state`, and an OpenBao availability metric feed the alerts in `docs/operations/observability.md`.

## 7. Results template (copy into `specs/006-key-lifecycle/research.md`)
| Date | Experiment | Setup (OpenBao and client versions; mode; instance counts) | Result (pass/fail, numbers) | Evidence (link) |
|---|---|---|---|---|

Decision record: Transit, KV or hybrid for signing; the NFR-AVAIL-002 wording the owner approves; the isolation model; the key naming scheme; lifecycle confirmation; residual risks.

## 8. Deliverables and follow-ups
1. ADR-006 decided with measurements; the key state diagram confirmed in `docs/architecture/state-machines.md`.
2. Spec 006: remove the S2 `[NEEDS CLARIFICATION]` and settle the dual-approval mechanics for platform key revocation (separate open question, owner input needed); spec 007 signing path updated.
3. Runbook updates: `docs/operations/runbooks/key-compromise.md`, `openbao-sealed.md` and `docs/operations/backup-recovery-dr.md` with the verified ceremony and timings.
4. `docs/requirements/nfr-catalogue.md` NFR-AVAIL-002 reworded if Transit is chosen (owner approval).
5. Dependency inventory: lock the OpenBao version, verify its MPL-2.0 licence text and the "unmodified" condition, and add any client library only if one is chosen.
