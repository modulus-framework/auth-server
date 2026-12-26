# Open questions and decisions

Generated 2026-11-19 from module specs plus owner decisions. All `[NEEDS CLARIFICATION]` items in R1 specs must reach zero before the corresponding `plan.md` is accepted.

## Decisions taken by delegation (2026-12-26): confirm or override

The owner asked the assistant to decide these. Reverse any you disagree with.

| Item | Decision |
|---|---|
| 011 approval from an existing device | A new challenge call for the approving browser; the signed message names the device being approved; administrators keep approval in every mode; the person is not mailed about a waiting device. Spec 011 section 9. Not built yet. |
| Production PostgreSQL replication | **Production should run one synchronous standby** (`synchronous_commit = remote_apply`): an acknowledged change is on the standby, so a failover loses no acknowledged write (rehearsal B). Writes block while the standby is down; the runbook must say how to switch to asynchronous, as an audited operator act. Asynchronous is not the production default, because under partition it lost acknowledged writes and left a second writer (B8). The shipped production compose has no standby yet: that is the work this decision creates (see `implementation-status.md`). Also: the old primary must be stopped before a promotion; nothing fences it. |

## Baseline decision record (2026-12-26, review of the delegated decisions)

Recommended by a reviewer and recorded as the implementation baseline. Items marked **built** are in the code; the rest are decisions for the work that follows.

| Area | Decision |
|---|---|
| Existing-device challenge | Keep: `POST /account/v1/devices/challenges`, 60 s, single use, atomically consumed. Bound to the account, the approving device, the target device and the action; verified against the approving device's registered key. Not built. |
| Same-person approval | Keep: the approver must be an approved device of the same person, and never the target. Not built. |
| Administrator approval | Keep as the recovery path, with fresh authentication, `device.approve` and an audit record. **Built:** an administrator may not approve a device of their own (`device.self_approval`). |
| Enrollment codes | Keep in every mode: single use, scoped to the person, 24 h, hashed, audited. **Built.** |
| Email notices for devices | Not built yet. |
| Synchronous standby | Keep as the production default (`remote_apply`). Needs your approval before the deployment changes. |
| Audited asynchronous switch | Keep, with conditions: an authorized operator switches during an outage; the reason, time, identity and incident reference are recorded; the system reports that acknowledged writes may be lost; returning to synchronous requires the standby to have caught up. Not built. |
| Old-primary fencing | Mandatory before any promotion: positively disable its writes. Until reliable fencing exists, promotion is manual, never automatic. Not built. |
| Five-minute device approval window | Keep: pending state held server-side, no session until approval, pending sign-in expires after 5 minutes. Built, except that the pending state is cookie-based (the reviewer's "pending response" wording is not literal; the effect is the same). |
| Monitor mode, unknown browsers | Keep with restrictions: the browser may continue, its session is marked untrusted and the event is recorded; it is not an approved device; sensitive operations should be restricted while monitor mode is active. Marking and restriction not built. |
| Six local commits | Push after preflight checks, to a feature branch rather than a protected branch. Awaiting the owner's go-ahead. |
| Next implementation | Existing-device approval. Standby deployment waits for approval. |

## Owner decisions required

| # | Decision | Recommendation | Needed by |
|---|---|---|---|
| D1 | Synvro's own licence (ADR-015) | **Decided: MIT** (owner, 2026-11-20) | done |
| D2 | NFR targets (availability, RPO/RTO, capacity) | **Decided:** catalogue accepted; NFR-PERF-001 revised to 25 logins/s, NFR-PERF-006/007 added, Argon2id tuned for ≈100 ms; NFR-AVAIL-002 reworded 2026-11-21 after spike S2 (OpenBao down stops issuance immediately) | done |
| D3 | R1 scope definition (F-01) | **Decided:** confirmed; all specified R1 scope stays, no cut line (roadmap §1.1); schedule re-validated at M0 exit | done |
| D4 | Admin access to organization user data only via break-glass (F-09) | **Decided:** yes; two distinct non-requester approvers (one a platform owner), 4 h, organization owner notified and can revoke, credentials never exposed | done |
| D5 | Product name/domain defaults for dev | **Decided:** `*.auth.localhost` default (see deployment.md), `localtest.me` as fallback | done |

## Spikes

See `docs/architecture/spikes/` (S1 OpenIddict multi-organization, S2 OpenBao keys, S3 RLS + EF, S4 auth portal topology, plus the R3 SAML library spike).

## Per-module open questions

- **001 Organization and tenancy:** S3 result: **resolved 2026-11-21.** `set_config(..., true)` per transaction works under Npgsql pooling; PgBouncer transaction mode was not tested and is not part of the reference topology (see ADR-002).
- **001 Organization and tenancy:** Confirm slug reservation default of 365 days and PendingDeletion grace of 30 days (proposed).
- **003 Notifications:** `retryDelivery` (retry of a dead-lettered delivery) conflicts with FR-NTF-004: the sealed payload, which holds the reset or invitation link, is deleted when a message is dead-lettered, so there is nothing to resend. Options: (a) drop the endpoint and let the originating flow (password reset, invitation) issue a fresh message, (b) keep the payload of dead letters for a short, fixed period (a link that is still valid is then stored longer than the history rule allows). The endpoint is not built; proposed: (a). Owner to decide.
- **003 Notifications:** Verify licence/version of the dev mail-capture tool (Mailpit) and MailKit before adding to the inventory.
- **004 Users and credentials:** Choose breached-password list source and update cadence (offline k-anonymity file; licence of the list must allow redistribution).
- **004 Users and credentials:** Confirm account-deletion grace of 14 days (proposed).
- **011 Sessions and devices (device lock, A-15, ADR-019):** Confirm proposed defaults: default `mode=off` and `approval_mode=admin`; `max_devices_per_user=3`; pending enrollment expires after 72 h; enrollment code TTL 24 h; browsers supported through a WebCrypto non-extractable key (R1), native attestation and DPoP in R2.
- **006 Key lifecycle:** S2 result: **resolved 2026-11-21.** Transit signing (ADR-006); NFR-AVAIL-002 reworded by owner decision. E6 (revocation propagation across instances) and E9 (Data Protection key ring) move into module 006 and 000 tests.
- **006 Key lifecycle:** Define platform-level dual-approval mechanics for key revocation.
- **007 OIDC / OAuth 2.0 protocol layer:** S1 result: **resolved 2026-11-21.** Option (a) (ADR-003). Built in: PAR, mTLS client authentication, device flow and token exchange (enable by configuration in their releases). Custom: back-channel logout sender, dynamic client registration. Not available: DPoP.
- **009 Authentication flows and Auth Portal:** S4 result: **resolved 2026-11-21.** Option (b) (ADR-007); Fluid is the shared template engine; residual browser-level checks move into the 009, 017 and 018 test plans.
- **011 Sessions and devices:** Choose an offline GeoIP database and check its licence terms for redistribution.
- **016 Management API and platform services:** Select the PDF generation library after licence review (QuestPDF is excluded as it is not OSI-licensed).
- **017 Identity Console (React):** Confirm UI component set: Radix primitives + Tailwind; check the accessibility of the chosen data-grid component.
- **010 MFA (R1):** the authenticator contract (FR-MFA-008) is frozen in R1 (replaces the earlier "extension point must be stable" question); review it against the R2 and R3 outlines before accepting the plan.
- **101 SCIM 2.0 provisioning (R2):** Interoperability test targets (Entra ID, Okta developer tenants).
- **101 SCIM 2.0 provisioning (R2):** Filter grammar parser: custom, needs a fuzz-test plan.
- **102 Advanced ABAC and OPA seam (R2):** OPA deployment model and latency budget.
- **103 Advanced security monitoring (R2):** Requires a stable R1 security-event schema.
- **200 SAML 2.0 IdP and SP (R3):** Library and licence selection (ADR-017) must complete first.
- **201 Advanced enterprise federation (R3):** Isolation proof obligations for BR-006.
- **202 Risk-based authentication (R3):** Privacy impact assessment; offline GeoIP dependency.

## Decisions taken by owner delegation (2026-11-20): confirm or override
The owner asked the assistant to decide these. They are recorded in the outline specs and ADR-020; reverse any you disagree with.

| Spec | Decision |
|---|---|
| 105 Mobile push | Open protocol plus iOS and Android SDKs and a reference sample app; no store-published authenticator app. Each organization supplies its own APNs and FCM credentials; adapters use plain HTTP APIs. Number matching mandatory. Release R3. |
| 100 Passkeys and security keys | RP ID = exact organization primary hostname; hostname change is a guarded operation with user-impact warning; attestation `none` (default), `packed`, `fido-u2f` with a manual AAGUID allow-list; FIDO Metadata Service not used at R2. |
| 104 Phone OTP | Organization brings its own provider; generic HTTP adapter first, at most one vendor adapter after licence check; cost and regulation on the organization operator. |
| 106 Authentication policy | `acr`: `urn:synvro:acr:sf`, `urn:synvro:acr:mfa`, `urn:synvro:acr:phr`; platform admins require `phr` after an enrollment grace period, organization admins `mfa` by default. |
| Release placement | 100, 104, 106 in R2; 105 in R3 (promotable). |
| Licences | No unverified dependency or provider enters the build; each stays "to verify" in the dependency inventory until its licence text is checked. |

All owner decisions D1–D5 are now decided.

## Casdoor-parity extension (BRS-v1.1 A-18, 2026-11-21)
- **022 Social login providers:** which presets ship in R1.1; own adapters or a provider package (licence check first).
- **107 LDAP/AD sync:** LDAP client library and licence; is the read-only LDAP facade in R2.
- **108 External DB syncers:** fixed query templates or free SQL; supported databases and driver licences.
- **109 RADIUS:** library or own implementation; RadSec by default.
- **110 MCP and dynamic client registration:** depends on spike S1; default policy for dynamically registered public clients.
- **203 Kerberos, 204 CAS:** demand check before specifying.

- **001 Settings ceilings (FR-RLM-005):** the spec names "platform ceilings" without numbers. Implemented as configuration with proposed values: minimum password length 12 (was 10 until 2026-11-26, below the security baseline's 12; architect decision delegated by the owner), MFA not forced, maximum session lifetime 30 days (43200 min). Owner to confirm or change; the organization default is minLength 12, MFA off, session 12 h.

- **003 Organization default notification language (FR-NTF-003):** the fallback chain names an "organization default", but no organization setting (module 001) holds a language. Proposed: add `settings.defaultLocale` (BCP 47, default `en`) to module 001 and implement `IOrganizationDefaultLocale` from it. Until then the chain is user locale, its language, `en`.

## 2026-12-07
- **004 Tokens across an organization's suspension (state-machines.md, FR-OID-010). Decided 2026-12-07 by the owner: option (b), AS-RLM-50.** while an organization is `Suspended` every request to its host is refused (403), introspection included, so a resource server using `RevocationCheck: Introspect` refuses. Suspension revokes nothing, though: once the organization is activated again, an access token issued before the suspension is active again until its `exp` (at most 10 minutes; refresh tokens and sessions likewise), shown by `compose-introspection-check.py`. state-machines.md says existing sessions are not valid while `Suspended` and is silent about after. Options: (a) accept: suspension is a pause; (b) on suspension, sign everyone in the organization out (the existing per-organization sign-out gate and Worker sweep, FR-SES-013), so nothing from before comes back. Recommendation: (b), since a suspension is usually a response to abuse or a compromise and the mechanism exists.

## 2026-11-25
- The R1 questions waiting on the owner were decided by the architect at the owner's request: see the table in `implementation-status.md`. 003 `retryDelivery`: option (a), no endpoint. R2 and R3 questions stay open.
