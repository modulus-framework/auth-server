# Proposal: recovering an organization whose owner lost access

**Status:** Draft, **not accepted** (2026-11-29). Nothing here is a requirement and nothing may be built from it until the owner answers section 3 and accepts it. On acceptance, the text moves into `spec.md` and the traceability, contract, permission catalogue, plan and tasks follow.
**Covers:** the lost-owner part of gap G-11. Not tenants created before 2026-11-25 (G-14) and not data access (break-glass, FR-PLT-007).

## 1. Already decided
From `spec.md` section 9 (architect decision, 2026-11-25, delegated by the owner): it follows the break-glass pattern of owner decision D4. Two distinct platform approvers who are not the requester, one of them a platform owner, with step-up, issue a new owner invitation. It is audited, the previous owner address is told, and platform administrators get no access to the tenant.

## 2. Proposed text
Items marked **(Qn)** depend on a question in section 3 and assume its recommended answer.

**FR-RLM-009 (proposed)** A platform administrator may request owner recovery for one organization that has had an owner accept (before that, the resend and replace operations of FR-RLM-001 apply), naming the new owner's address, a reason and a ticket reference. The request stays pending until two distinct platform administrators other than the requester, at least one a platform owner, approve it. Request and each approval need recent step-up; each approval is for exactly the address and organization shown, which cannot be edited. After the second approval and the waiting period **(Q1)**, one invitation is sent to that address in that organization; its acceptance grants `organization-owner` there and nowhere else. Nothing is granted before acceptance. Every owner of the organization at the time of the request is told by email at request time and when the invitation is sent, and can cancel the recovery until it is accepted **(Q2)**. A pending request expires **(Q4)**. At most one recovery per organization is open at a time. Each step, including refusal, cancellation and expiry, is audited in the same transaction, in the platform's and the organization's trails. Addresses are put in no event or log. Platform administrators get no access to the organization's users, roles or data, and no response tells them whether an address already belongs to a user there.

**Scenarios (proposed)**
- AS-RLM-19 Given a pending request, when the requester approves it, one person approves twice, or neither approver is a platform owner, then no invitation is sent. With two distinct other approvers, one a platform owner, it is approved.
- AS-RLM-20 Given a requester or approver without recent step-up, or a machine client, then the action is refused and nothing changes.
- AS-RLM-21 Given an organization where no owner has ever accepted, then a request is refused and points to resend or replace. Given the Platform Organization, then it is refused **(Q5)**.
- AS-RLM-22 Given an open recovery, when a second one is requested, then it is refused.
- AS-RLM-23 Given a request, then every current owner is mailed at request time. Given the waiting period has not passed, then no invitation exists.
- AS-RLM-24 Given a current owner cancels before acceptance, then the recovery ends, any sent link stops working and nothing was granted.
- AS-RLM-25 Given a pending request older than the limit, then it expires and cannot be approved.
- AS-RLM-26 Given the invitation is accepted, then that user holds `organization-owner` of that organization only, and earlier owners are changed only as decided in **Q3**.
- AS-RLM-27 Given any step, then exactly one audit record per trail is written with it, a failed write leaves nothing changed, and no event or log holds an address.
- AS-RLM-28 Given any platform administrator, before and after recovery, then reading or changing the organization's users, roles or data is refused, and responses are the same whether or not the address belongs to a user there.

**Abuse cases to cover:** colluding or compromised platform administrators taking over a tenant (two approvers, waiting period, notice and cancellation, audit in the tenant's trail); an address changed between approvals (immutable request); a false "lost access" claim made by phone or ticket (the product cannot verify it; the runbook must say how the claimant's identity is checked).

## 3. Questions for the owner
| # | Question | Recommended answer and reason |
|---|---|---|
| Q1 | Is there a waiting period between the second approval and the invitation? The decision does not mention one. | **Yes, 72 hours, not shortenable.** Without it the notice to the old owner arrives too late to stop a takeover. Cost: a real lockout lasts 3 days longer. |
| Q2 | May a current owner cancel? | **Yes**, from a signed-in session with step-up, not by a link in the mail alone: a stolen mailbox should not decide. An owner who truly lost access cannot cancel, which is correct. If the thief of an account cancels, handle it offline (suspend the organization). |
| Q3 | What happens to the earlier owners' role and sessions on acceptance? | **Nothing automatically.** The new owner removes or suspends them with the normal operations, which keeps platform administrators out of the tenant. This needs those operations to work for an owner's role: to be confirmed in the plan. Alternative: suspend all earlier owners at acceptance, which is safer after a compromise but locks out good co-owners. |
| Q4 | How long may a request wait for approvals? | **7 days.** The invitation keeps the organization's invitation lifetime. |
| Q5 | May it be used for the Platform Organization? | **No.** Its approvers could be the ones locked out; it needs the offline procedure. |
| Q6 | The pattern needs **three** eligible people (requester and two approvers), one approver a platform owner. What about smaller installations? | **No recovery in the product** below that, as for break-glass (FR-PLT-007). Note: FR-PLT-007 refers to a documented offline recovery procedure; it must exist before this is relied on. |
| Q7 | Which permissions? | **New `organization.owner_recovery.request` and `.approve`** for platform-owner and platform-admin, not the break-glass ones, so that data access and ownership can be granted apart. |
| Q8 | Which organization states allow it? | **`Active` only**; a state change ends an open recovery. |

## 4. Not covered
An organization whose owners have no working mail still gets a notice they cannot read. Identity proofing of the claimant stays an operator process. Break-glass itself, which this follows only as a pattern, is a separate requirement (FR-PLT-007).
