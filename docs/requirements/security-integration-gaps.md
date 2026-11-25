# Security and integration gaps

Owner direction of 2026-11-25: no new major feature starts until the current security and integration gaps are documented and prioritized. This is that list. Update it when a gap is closed or found.

## P0: decide, build or verify before further feature work
G-11 to G-14 follow the owner's implementation order of 2026-11-25.
| # | Gap | Why it matters | Next step |
|---|---|---|---|
| G-11 | **Tenant organizations have no administrator.** The Platform Organization part of the deadlock is fixed (see Closed). A new tenant still starts with no role holder. | Nobody can administer a tenant. | **Decided** (spec 001 FR-RLM-001, AS-RLM-15/16): mandatory `ownerEmail`, ownership on acceptance, resend and address replacement. Next to implement. Open clarification: recovering a lost owner after acceptance. |
| G-01 | The bootstrap client secret and the setup token are still printed to the web process's stderr. The token also lasts 15 minutes, not the 30 now specified. | Container logs keep a platform-organization credential. | **Decided** (spec 002 FR-PLT-001, AS-PLT-17/18): file delivery with a retrieval command, copy in OpenBao, forced rotation. Not implemented. Rotation is now possible and verified on the real stack, but nothing forces it. Open clarification: when it is enforced. |
| G-13 | The bootstrap client keeps `organization-owner` of the Platform Organization, so it has every action there that needs no step-up. | A service client with that reach may be able to affect a human account (for example before the owner has enrolled MFA). **Not yet analysed.** | Review each non-step-up permission it holds and propose a narrower bootstrap role. Review before G-01 is closed. |
| G-12 | A missing or malformed `Mfa:SecretKey` or `Applications:SecretPepper` does not stop startup; it fails at first use with a 500. | A misconfigured deployment looks healthy. | **Decided** (spec 000 FR-FND-005, AS-FND-11): refuse to start, and version keys so rotation keeps data readable. Not implemented. |
| G-14 | Existing installations are not upgraded: an owner created before 2026-11-25 has no `organization-owner`. | Such an installation stays locked. | Idempotent upgrade procedure (owner's step 6). Until then recreate development installations. |
| G-02 | The hosts use one OpenBao token; Compose gives them the development root token. No least-privilege policy exists. | "Reading the portal secret is restricted to authorized platform services" is not enforced by OpenBao today. | Policies per service (web provisioning: write the portal path; portal BFF: read it; nothing else), production token auth, a test that a wrong token is refused. |
| G-03 | Docker is not verified: this machine's `docker` is Podman's emulation. CI has no Compose job. | The owner asked for compatibility beyond Podman. | Run the five `scripts/compose-*` checks on a Docker Engine host, or add a CI job that does. |
| G-04 | CI has never run (nothing has been pushed). `openapi-lint` fails: in module 016, `POST .../reports/{type}` and `GET .../reports/{reportId}` are the same path template. 259 lint warnings remain (mostly missing operation descriptions). | A merge gate that has never passed is no gate. | **Owner decision** on the module 016 route (for example `POST .../reports` with `type` in the body). The module is not implemented. |
| G-05 | The gitleaks history scan has not run (it was not permitted in the development session). The baseline was checked by pattern search only. | A secret committed to history is hard to remove after a push. | Run gitleaks before the first push. |

## P1: outstanding, in the owner's order
| # | Gap | State and next step |
|---|---|---|
| G-07 | Portal secret lifecycle: no reader and no rotation. The secret cannot be replaced; after a leak the only response is to deactivate the client. The portal BFF that would read it, and `/account/callback`, do not exist yet. | Rotation design: platform-only command, new secret to the vault before commit, overlap, audit, never in a response. **Needs:** who or what triggers it. Depends on G-02. |
| G-08 | Two organization-creation fields are in the contract but not built: `ownerEmail` and `template`. | `ownerEmail` is decided and is part of G-11. `[NEEDS CLARIFICATION]` for `template`: which templates of default policies does FR-RLM-001 mean? The API refuses both with 422 (since 2026-11-25; before that it accepted and dropped them). |
| G-09 | Invitation delivery against a real mail server. | Queueing, SMTP delivery to Mailpit and acceptance are verified in Compose (2026-11-25, Podman). TLS delivery is tested in-process only. |
| G-10 | Private CA: no Compose run with a mounted bundle; a successful revocation check against a reachable CRL is untested. | Add to the mail Compose check. |

## P2: remaining MFA scope (MFA is **not** complete)
Group-based enforcement; trusted browsers; email one-time codes (R1.1); MFA audit history (AS-MFA-10); the common authenticator interface (AS-MFA-09); JSON management endpoints; QR-code enrolment (needs a dependency inventory entry first). Details in `specs/010-mfa-totp/tasks.md`.

## Other
- **Web agent follow-up:** regenerate the web client for `primaryHostname` (`docs/architecture/api/contract-changes.md`).
- **Exposure assessment, 2026-11-25 (G-01):** on the development machine no Synvro container or volume exists, so every installation whose credentials were logged has been destroyed and there is nothing left to revoke there. One local coding-session transcript holds 2 setup tokens printed during debugging (their databases no longer exist); none holds a bootstrap secret; the repository holds neither. **Not assessed:** any other machine, copy, log collector or backup, which only the owner knows about. Treat credentials of any surviving installation as compromised.
- **Closed on 2026-11-25:** the administration deadlock in the Platform Organization: setup gives the first person `organization-owner`, platform administrators must enrol MFA, and a service client no longer counts as the last owner (verified by `scripts/compose-mfa-check.py` with no database writes); G-06, both MFA emails verified by the same Compose check, which first found and fixed the missing MFA key in Compose; administrators could obtain the Account Portal client's secret or redirect its sign-ins (spec 008 tasks); SMTP private CA support; recovery-code correlation id test; licence gate and `check-all.ps1` failures.
