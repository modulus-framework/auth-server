# Runbook: Recovering an organization whose owner lost access

- **Trigger:** the owners of one tenant organization cannot administer it any more (left the company, lost the authenticator and the recovery codes, lost the mailbox), and someone asks to become its owner.
- **Roles:** three different platform people: a requester and two approvers, each `platform-owner` or `platform-admin`, at least one approver a `platform-owner`. A current owner of the tenant, if one can still sign in, can cancel.
- **Related:** spec 001 FR-RLM-009 and section 9, spec 002 FR-PLT-003, `docs/architecture/state-machines.md` (Owner recovery), `scripts/compose-owner-recovery-check.py`.
- **Last reviewed:** 2026-11-29 (the steps run in the Compose check with the 72 hour wait skipped; the identity check of section A has not been tried by anyone; validate in a game day before R1). There is no Console screen: every step is an admin API call.

## Before you need it
1. Have three active platform administrators now. With fewer, the product offers no recovery. Invite them with `POST /admin/v1/platform/admins` (needs `platform-owner` and step-up); each accepts the mailed link and sets up an authenticator. If the link expired: `POST /admin/v1/platform/admins/{adminId}/invitation:resend`.
2. Check that mail from the installation is delivered. Every notice and the invitation are mail.

## A. Check the claim, before requesting anything
The product cannot tell whether a claim of lost access is true. A false one hands a whole organization to a stranger, and the two approvals protect only if the approvers check for themselves.
1. Do not use contact details given in the request. Reach the organization through a contact you held before the request (contract, billing, an earlier ticket).
2. Confirm with a person entitled to speak for the organization (a different person from the claimant where there is one) that the claimant should own it, and that the new address is the claimant's.
3. Ask why the current owners cannot act. If one of them can sign in, no recovery is needed: they assign the role themselves.
4. Record in a ticket who was contacted, how, and what was said. Each approver checks the ticket and repeats step 1 or 2 for themselves.
5. Treat urgency, a recently changed contact address, or a request that arrives from the new address only as reasons to stop.

## B. Request and approve
1. Requester: `POST /admin/v1/organizations/{organizationId}/owner-recoveries` with `ownerEmail`, `reason` and `ticketReference`. The address cannot be changed afterwards; a wrong one means a new request (see D). The earlier owners with a verified address are mailed at once.
2. Two others each: `GET .../owner-recoveries`, compare the address and the organization with the ticket, then `POST .../owner-recoveries/{recoveryId}:approve`. A request not approved within 7 days expires.
3. After the second approval at least 72 hours pass. This cannot be shortened. Do not edit the database to shorten it.
4. The Worker then sends the invitation and mails the earlier owners again. The recovery is `Invited` for the organization's invitation lifetime. If it stays `Waiting` well past the time, check that the Worker runs (its log reports a recovery it could not handle).

## C. What the claimant gets
- **No account with that address, or one that never accepted an invitation:** a link on the organization's host to choose a password. They then sign in to the Console, which makes them set up an authenticator.
- **An active account:** a link to a confirmation page. They must sign in as that account after the link was sent, then confirm. The mail's subject and first line say "finish setting up your account"; that is expected.
- **Any other account** (suspended, locked, deactivated, archived, or several that cannot be told apart): nothing changes and they are mailed that the account is not active. The platform sees `Invited`, as in the other cases. Fix the account only if the organization can; otherwise wait for the expiry and request another address.

Platform administrators cannot see which case applies, by design. Ask the claimant what the mail says.

## D. Stopping a recovery
- A current owner: `GET /admin/v1/organizations/{organizationId}/owner-recovery`, then `POST .../owner-recovery/{recoveryId}:cancel` (a signed-in person holding `organization-owner`, with step-up). Any link already sent stops working.
- **Platform administrators cannot cancel.** After a wrong address, either an owner cancels, or the request expires (7 days if unapproved; the invitation lifetime once sent). Suspending the organization ends an open recovery, but stops the whole organization; do that only if the recovery itself is an attack, for example a wrong address that was already invited.
- If a thief of an owner's account keeps cancelling, suspend the organization and handle it outside the product.

## E. Straight after acceptance (the new owner, with the platform operator watching the clock)
Acceptance changes nothing about the earlier owners. **Until the new owner acts, an earlier owner who can still sign in has the same powers and can suspend the new one first.**
1. Sign in to the Console on the organization's host.
2. If the account existed before the recovery: check its email addresses and password, and set up a new authenticator. An organization administrator who may edit users could have prepared it.
3. Remove or suspend the earlier owners who should not remain (role assignments, or user suspension, which ends their sessions and tokens). Removing the owner role leaves their other roles.
4. Review the roles of all other users and of all clients, and the applications and their secrets.
5. Search the organization's audit trail (`GET .../audit-events`) since before the owner was lost.

## Verification
- The recovery is `Accepted`; `GET .../role-assignments` shows the new owner.
- The organization's trail and the platform's each hold `organization.owner_recovery.request`, two `.approve`, `.invite` and `.accept`. (There is no way yet to read the platform chain through the API; `POST /admin/v1/audit:verify?chain=platform` checks that it is whole.)

## Escalation
With fewer than three eligible people, for the Platform Organization, or when an organization is not `Active`, the product offers no recovery. There is no documented offline procedure yet; do not improvise one in the database.
