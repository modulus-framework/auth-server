# Security and integration gaps

Owner direction of 2026-11-25: no new major feature starts until the current security and integration gaps are documented and prioritized. This is that list. Update it when a gap is closed or found.

## P0: decide or verify before further feature work
| # | Gap | Why it matters | Next step |
|---|---|---|---|
| G-11 | **Administration deadlock.** No person can hold an organization role. `role.assign` belongs to organization roles and needs step-up: the bootstrap client has `organization-owner` but a machine client can never do step-up; the first owner can, but holds only `platform-owner` (403 `authz.denied`). Tenant organizations start with no role holder at all. | Every step-up action of an organization is unusable through the API, including MFA reset, role assignment and client secret rotation. Reproduced on the real stack by `scripts/compose-mfa-check.py`. | **Owner decision.** Suggested: first-run setup also gives the owner `organization-owner` of the Platform Organization. Tenants need their own answer (ties to `ownerEmail`, G-08). Do not weaken step-up. |
| G-01 | The bootstrap admin client secret is printed to the web process's stderr (`ConsoleBootstrapSecretSink`), so container logs keep a platform-organization credential. | Conflicts with "never log secrets". Anyone who can read logs, or a log collector, gets an `organization-owner` client of the Platform Organization. **The secret cannot be rotated** until G-11 is solved: rotation needs step-up. | **Owner decision:** deliver it another way (for example to a one-time file or to OpenBao, or through an operator command), then require rotation. The setup token is printed the same way and should be decided with it. |
| G-02 | The hosts use one OpenBao token; Compose gives them the development root token. No least-privilege policy exists. | "Reading the portal secret is restricted to authorized platform services" is not enforced by OpenBao today. | Policies per service (web provisioning: write the portal path; portal BFF: read it; nothing else), production token auth, a test that a wrong token is refused. |
| G-03 | Docker is not verified: this machine's `docker` is Podman's emulation. CI has no Compose job. | The owner asked for compatibility beyond Podman. | Run the five `scripts/compose-*` checks on a Docker Engine host, or add a CI job that does. |
| G-04 | CI has never run (no remote). `openapi-lint` fails: in module 016, `POST .../reports/{type}` and `GET .../reports/{reportId}` are the same path template. 259 lint warnings remain (mostly missing operation descriptions). | A merge gate that has never passed is no gate. | **Owner decision** on the module 016 route (for example `POST .../reports` with `type` in the body). The module is not implemented. |
| G-05 | The gitleaks history scan has not run (it was not permitted in the development session). The baseline was checked by pattern search only. | A secret committed to history is hard to remove after a push. | Run gitleaks before the first push. |

## P1: outstanding, in the owner's order
| # | Gap | State and next step |
|---|---|---|
| G-07 | Portal secret lifecycle: no reader and no rotation. The secret cannot be replaced; after a leak the only response is to deactivate the client. The portal BFF that would read it, and `/account/callback`, do not exist yet. | Rotation design: platform-only command, new secret to the vault before commit, overlap, audit, never in a response. **Needs:** who or what triggers it. Depends on G-02. |
| G-08 | `ownerEmail` and `template` of organization creation are in the contract but not implemented. | `[NEEDS CLARIFICATION]`: confirm what spec 001 intends for each (an invitation to the first owner? which templates exist?) before building. The API now refuses both with 422 (2026-11-25); before that it accepted and dropped them. |
| G-09 | Invitation delivery against a real mail server. | Queueing, SMTP delivery to Mailpit and acceptance are verified in Compose (2026-11-25, Podman). TLS delivery is tested in-process only. |
| G-12 | A missing or malformed `Mfa:SecretKey` (and `Applications:SecretPepper`) does not stop startup; it fails at first use with a 500. | A misconfigured deployment looks healthy; where MFA is required, users cannot sign in. This is how Compose shipped without the MFA key. | Suggested: stop startup outside tests, as `Notifications:PayloadKey` already does. |
| G-10 | Private CA: no Compose run with a mounted bundle; a successful revocation check against a reachable CRL is untested. | Add to the mail Compose check. |

## P2: remaining MFA scope (MFA is **not** complete)
Group-based enforcement; trusted browsers; email one-time codes (R1.1); MFA audit history (AS-MFA-10); the common authenticator interface (AS-MFA-09); JSON management endpoints; QR-code enrolment (needs a dependency inventory entry first). Details in `specs/010-mfa-totp/tasks.md`.

## Other
- **Web agent follow-up:** regenerate the web client for `primaryHostname` (`docs/architecture/api/contract-changes.md`).
- **Closed on 2026-11-25:** G-06, both MFA emails verified in Compose (`scripts/compose-mfa-check.py`; the owner's role is set by SQL because of G-11), which found and fixed the missing MFA key in Compose; administrators could obtain the Account Portal client's secret or redirect its sign-ins (spec 008 tasks); SMTP private CA support; recovery-code correlation id test; licence gate and `check-all.ps1` failures.
