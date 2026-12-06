# Proposal: the sign-out sweep as a Worker job (FR-SES-013, G-44)

Status: **accepted by the owner 2026-12-06** (compatible contract, SQL in `Protocol.Infrastructure`, about 15 seconds of delay) with one change found while building: the Worker cannot sign back-channel logout tokens (keys and issuer are the issuing process's), so **the request still queues the logouts** (one set-based read, no revocation) and only the family revocation moved. Built the same day; the migration is `0005`, not `0006`. Also found and fixed: `SignedOutBeforeAsync` always returned null against PostgreSQL (the value was read as `DateTimeOffset` from a scalar), so the sign-out gate had never applied; it is now covered by a test on the real store.

## Today

`SignOutAllAsync` (one transaction) sets `sessions.organization_sign_outs.valid_from` and ends the open sessions with one `UPDATE`. That is what makes the sign-out **immediate**: sessions, codes, refresh tokens and admin tokens of earlier sign-ins are refused from then on. Then, still inside the request, `IOrganizationTokenRevoker.RevokeForPersonsAsync` walks every valid person authorization one by one (OpenIddict managers), revokes it and its tokens, and queues back-channel logouts. For a large organization this loop is what makes the request slow and what can fail half way (the caller repeats the request; AS-SES-26).

## Proposal

Keep the gate and the session `UPDATE` in the request. Move only the token-family walk to the Worker.

1. **Queue.** Migration `0006` (expand only): `sessions.organization_sign_outs` gets `swept_through timestamptz NULL`. A row is *pending* while `swept_through IS NULL OR swept_through < valid_from`.
2. **Job** (`SignOutSweep`, Worker, next to the retention job): a platform-scope read lists pending organizations (same advisory-lock pattern as `TokenRetentionRunner`; one instance at a time); for each, in batches with the organization set, it revokes valid person authorizations and their tokens, queues the back-channel logouts, then sets `swept_through = valid_from` read at the start (a sign-out that arrives during the sweep stays pending). Idempotent; a failed organization is retried on the next tick and does not stop the others. Interval 15 s (setting), metrics: pending count, oldest pending age, failures.
3. **How the Worker reaches the tokens.** The Worker does not host OpenIddict and should not (ADR on OpenIddict packages: Protocol's Infrastructure project only). The job therefore lives in `Protocol.Infrastructure` and uses SQL on `protocol.oidc_authorizations` and `protocol.oidc_tokens`, like `ProtocolPruner` does, instead of the managers. Risk: the managers also fire OpenIddict's own revocation steps; the SQL must set the same statuses (`revoked`, `inactive_at`) and the audited-revocation convention must be kept. This needs a spike test comparing a family revoked by the managers with one revoked by the job.
4. **Response and contract.** `tokenFamilies` can no longer be known when the request returns. Proposed change to `…/sessions:revoke-all` (and the tenant route): the response becomes `{ sessions, tokenFamilies: null, sweep: "pending" }`; the count of families goes into the audit record written by the job (`session.revoke_organization.swept`, ids and counts only). This is a **breaking** change for any client reading `tokenFamilies` as an integer (the Console shows only `sessions`). Alternative: keep `tokenFamilies` as the number *pending at the time* (a cheap `COUNT`), which keeps the contract compatible.
5. **Key revocation with `signOutEveryone`** calls the same fast part and leaves the sweep to the job; the key is revoked without waiting for it. Applications that check access tokens offline are unaffected (10 minutes, as today).
6. **Visibility.** `GET …/sessions/sign-out` is not added; the operator sees pending sweeps in the metrics and the runbook alert (`SignOutSweepStalled` when the oldest pending is older than 10 minutes).

## Behaviour (acceptance scenarios, to be numbered in spec.md when accepted)

- Given a sign-out, when the request returns, then no earlier session, code, refresh token or admin token works (unchanged), and the families are revoked by the Worker within one interval.
- Given the Worker is stopped, then the gate still refuses earlier sign-ins, and the pending age grows and alerts.
- Given a failure half way, then the next run finishes it and revokes nothing twice.
- Given two Worker instances, then only one sweeps.
- Given a second sign-out during a sweep, then the organization stays pending until swept again.
- Back-channel logouts are queued once per session, as today.

## Decisions for the owner

1. **Contract:** breaking (`tokenFamilies: null`) or compatible (number pending)? Recommendation: compatible.
2. **SQL instead of the OpenIddict managers** inside `Protocol.Infrastructure` (point 3). Recommendation: yes, with the comparison test.
3. **Acceptable delay** for the family revocation: 15 s interval, alert at 10 minutes. Recommendation: accept; the gate is what protects, the sweep tidies.

Not in this proposal: the access tokens applications check offline (G-44, stays 10 minutes), the second approver, restore.
