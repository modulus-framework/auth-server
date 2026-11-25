# Licence policy (Constitution IX, ADR-014, BRS §2)

## 1. Rule
The core platform must be buildable, deployable and operable with **zero software licence cost**, and no feature may require a commercial component. Every dependency must pass this policy before it is added.

## 2. Allow-list (may be referenced and linked)
MIT · MIT-0 · Apache-2.0 · BSD-2-Clause · BSD-3-Clause · ISC · PostgreSQL License · 0BSD · Unlicense/CC0 / CC0-1.0 (code) · Python-2.0 (PSF) · BlueOak-1.0.0 · MPL-2.0 **unmodified** (file-level copyleft; keep modifications upstream or isolate).

## 3. Conditional
| Licence | Allowed only as |
|---|---|
| AGPL-3.0 / GPL-3.0 / GPL-2.0 | A **separate, unmodified service or tool** that is not linked or bundled into Synvro binaries (e.g. Grafana OSS dashboards, HAProxy, a load-test tool). Network-interaction obligations reviewed per distribution. |
| LGPL | Dynamically linked library with the replacement right preserved; needs an ADR. |
| Source-available (BSL, SSPL, Elastic, community-licence) | Not allowed in the product; build/test tools only after review. |
| Commercial/dual-licence with paid tier | Not allowed if any used feature sits in the paid tier. |

## 4. Process
1. Propose the dependency with exact package, version and the licence text from that version (not a README badge).
2. Check for dual editions, feature gating, and transitive dependencies (SBOM).
3. Record in `dependency-inventory.md` (status *Verified* only after step 1–2 are done).
4. CI gate: licence scanner fails on anything outside the allow-list or missing from the inventory; SBOM (CycloneDX) is published per build.
5. Re-verify on every version bump of a direct dependency (automated) and quarterly for the inventory.

## 5. Owner decisions
- **Synvro's own licence:** MIT (ADR-015, accepted). Release artefacts carry the dependency notices and the SBOM; a `LICENSE` file is required at the repository root before the first public release.
- **Distribution to customers:** if binaries are distributed, copyleft and notice obligations of every dependency must be re-checked (BRS §2).

## 6. Known cautions (from the BRS)
- *Redis vs Valkey:* use Valkey; do not pull Redis-licensed server components. Client libraries are separately licensed and checked.
- *Grafana:* AGPL; optional separate service only.
- *Any SAML library:* unverified; see spike S5 / ADR-017.
- *PDF libraries:* some popular libraries use community or commercial licences; select only after review (spec 016).
