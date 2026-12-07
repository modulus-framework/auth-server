# Proposal: a platform owner lists another organization's keys

**Status:** Policy direction approved 2026-12-06; **the contract and the four recommended answers below accepted by the owner on 2026-12-06** ("I accept your recommendation": `key.read_tenant` for platform-owner only, no step-up, a tenant's 404 counted not chained, success also in the target's trail). **Built 2026-12-06 (AS-KEY-21), with the Console "Keys" action (4 screen tests); not run in a browser or on the Compose stack**; the audit record holds no row count (records hold ids only). (gap G-44). Written on the owner's safeguards: a dedicated permission, a separate platform-level read endpoint, every success and every denial audited, metadata only.

## Problem
A platform owner may revoke a tenant's key (`key.revoke_tenant`, AS-KEY-12) but only if they already know its `kid`. `GET /admin/v1/organizations/{organizationId}/keys` answers 404 for any organization but the caller's own, so during an incident the `kid` has to come from SQL or a log, and the Console has nothing to show.

## Requirement (proposed FR-KEY-0xx)
A platform owner holding `key.read_tenant` can list the key versions of any organization, seeing only what is needed to choose a key to revoke. Each listing, allowed or refused, leaves an audit record.

## Contract (proposed, additive)
`GET /admin/v1/platform/organizations/{organizationId}/keys` (`listTenantKeys`), a new route beside `/admin/v1/platform/admins`. The existing organization-scoped route is **not changed**: it still answers 404 for another organization.

| Item | Proposal |
|---|---|
| Permission | New `key.read_tenant`, held by `platform-owner` only. Not implied by `key.revoke_tenant`, `key.read` or any other permission. |
| Step-up | Not required (read only). Open question 2. |
| Query | `purpose` (signing, encryption) and `state`, both optional. One page, as today (an organization has few key versions). |
| 200 | `{ items: [TenantKeyVersion], nextCursor: null }`. |
| `TenantKeyVersion` | `kid`, `purpose`, `algorithm`, `state`, `activateAt`, `retireAt`, `revokedAt`, `createdAt`. A subset of `KeyVersion`. **Not returned:** `revokedReason` (free text a tenant administrator may have written), the OpenBao reference, wrapped data keys, public key material, key usage counts. |
| 403 | A caller acting on the platform without `key.read_tenant` (`authz.denied`). |
| 404 | A caller not acting on the platform (the route does not exist for them), and an unknown or deleted organization. |
| 409 | none. |

The platform's own organization is allowed in the list (its keys are already visible to platform owners through the organization-scoped route; the response is the same subset).

## Audit
The query is an audited command (the pipeline writes the record in the same transaction, as for every privileged command), so the refusal path is audited too.

| Case | Record |
|---|---|
| Success | `key.tenant_list` in the **platform** trail and in the **target organization's** trail (as AS-SES-27 does): actor user id, target organization id, time, correlation id, filters used, number of rows. No key identifiers in the record. |
| 403 (platform caller without the permission) | `key.tenant_list` with result `denied`, actor, target organization, time, correlation id, in the platform trail. |
| 404 (caller not on the platform) | **Not** a platform-trail record per request: a tenant could fill the platform's chain (every record takes the chain lock). A counted security event `synvro.keys.tenant_list.refused` with no labels, plus the ordinary request log. Open question 3. |

## Console
On the platform host, each row of the organizations list gets a "Keys" action that opens the existing `KeysScreen` for that organization **read only** (no rotate, no ordinary revoke button) with a "Revoke…" button that uses the existing tenant revoke (`key.revoke_tenant`, step-up, reason). Nothing in the Console reads the new route unless the user holds `key.read_tenant`.

## Questions, with a recommendation for each
| # | Question | Recommendation |
|---|---|---|
| 1 | Hold `key.read_tenant` by platform-owner only? | Yes, as the owner said: never inherited from another permission. A platform administrator who needs it is given the role or asks an owner. |
| 2 | Step-up for a read? | No. The route returns metadata only and every call is audited. A step-up would slow an incident for no gain. |
| 3 | Audit a 404 from a tenant? | Count it, do not chain it (above). Say if you want it chained. |
| 4 | Also write the record into the target organization's trail? | Yes. The organization should be able to see that the platform looked (the same reasoning as AS-SES-27). It is visible only to them as "platform operator", with the user id, as for other platform actions. |

## Tests the implementation would carry
Permission matrix (owner, admin, auditor, tenant admin); the existing route still 404 for another organization; field allow-list (no reason, no reference, no key material; asserted on the raw JSON); both trails written on success and the platform trail on 403; nothing written for a 404 and the counter moved; erasure coverage unchanged (no new table); OpenAPI gate and a catalogue entry for `key.read_tenant`.
