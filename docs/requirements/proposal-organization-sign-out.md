# Proposal: sign out everyone in an organization

**Status:** Accepted by the owner on 2026-12-06 ("accept") and built as FR-SES-013 in spec 011, with the deviations listed below. The owner asked for it ("specify and build"); this is the specification to confirm first (gap G-44).

## Requirement (proposed FR-SES-013)
During an incident, an authorized administrator ends, in one action, every sign-in session of an organization and every token issued to its users. People can sign in again afterwards. It does not suspend the organization or revoke keys.

## Scenarios (proposed)
- AS-SES-24: with the permission, step-up and a reason, when it is run, then from that moment no earlier session, code, refresh token or access token of any user of that organization is accepted; other organizations are untouched; one audit record names the actor and the reason's presence, with the counts.
- AS-SES-25: without the permission or step-up, 403 and nothing changes.
- AS-SES-26: if it is interrupted, running it again finishes it.

## Questions, with a recommendation for each
| # | Question | Recommendation |
|---|---|---|
| 1 | Who may run it? | A new permission `session.revoke_all`: organization owner and security administrator, and a platform owner for any organization (the product has no such cross-organization path for keys, so this closes it for sessions). Not `unit-admin`. |
| 2 | The administrator's own session? | Ended too. After an incident nothing earlier should survive; they sign in again. |
| 3 | Machine clients (`client_credentials` tokens)? | Not included. Replace the client secret and the token ends by lifetime or revocation; ending them stops integrations without removing an attacker who has the secret. Offer it as an explicit option later. |
| 4 | How does it take effect at once for a large organization? | Keycloak has a per-realm not-before time. Recommended: store a per-organization "sessions valid from" time that session validation, the token endpoint and the account and admin APIs check, then a Worker job revokes the rows and queues back-channel logouts. Access tokens verified offline by a resource server still work until they expire (10 minutes). |
| 5 | Audit | One record for the command with counts, not one per session (every record takes the organization's chain lock). This differs from the per-session records of today's paths. |

## As built (2026-12-06)
- Own organization only at first; **since 2026-12-06 a platform owner may name another organization** (AS-SES-27, permission `session.revoke_tenant`, same route, 404 for anyone not on the platform, 409 for the Platform Organization, record in both trails). Tested with fakes for the platform checks (handler and trail), the existence check on real PostgreSQL, and the unchanged 404 of the end-to-end tests; **not driven end to end with a real platform owner or on the Compose stack**.
- The sweep runs inside the request, not in a Worker job (question 4): the time gate is what is immediate, the sweep only tidies. A very large organization makes the request slow; repeating it is safe.
- One audit record, without counts (the record holds ids only); the counts are in the response.
- Not covered: access tokens an application verifies offline (up to 10 minutes), `userinfo` for tokens already issued, machine clients.
