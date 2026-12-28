# State machines (authoritative)

> **Status:** Baseline · **Last updated:** 2026-11-19 · **Source:** spec-pack-plan.md, Part F3
> Values marked *(proposed)* are recommended defaults awaiting owner confirmation (see `docs/requirements/open-questions.md`).

Every spec must use these state names and transitions.

**Organization:** `Provisioning → Active ⇄ Suspended → Archived → PendingDeletion → Deleted`
- `Provisioning→Active` requires: hostname validated and unique, issuer set, initial signing and encryption keys created, default policies written, default roles seeded. Failure leaves `Provisioning` and is retried or rolled back (saga with compensations).
- `Suspended`: all auth, token, introspection and userinfo requests refused. Suspending signs everyone in the organization out (FR-SES-013, AS-RLM-50), so no session or token from before it is valid again after re-activation; people sign in again. Admin read access is retained. Reversible.
- `Archived`: read-only, no auth. Reversible by platform admin.
- `PendingDeletion`: grace period (default 30 days **(proposed)**), slug and hostnames reserved, restore possible. Then erasure (FR-RLM-010; once started, restore is refused): data is removed, secrets and keys are destroyed last by an operator, and only then it becomes `Deleted` with a tombstone `{organization_id, slug, deleted_at}`. Slug stays reserved for `slug_reservation_days` (default 365 **(proposed)**).

**Owner recovery** (FR-RLM-009): `AwaitingApproval → Waiting → Invited → Accepted`; `AwaitingApproval | Waiting | Invited → Cancelled`; `AwaitingApproval | Invited → Expired`. `Accepted`, `Cancelled` and `Expired` are final.
- `AwaitingApproval → Waiting` on the second valid approval; `Expired` when 7 days pass first. `Waiting → Invited` no earlier than 72 hours after that approval. `Invited → Expired` when the invitation's lifetime ends. `Cancelled` by a current owner, or when the organization leaves `Active`.

**User:** `Pending → Active ⇄ Inactive`, `Active ⇄ Locked` (automatic, time-boxed), `Active ⇄ Suspended`, `* → Archived`, `* → Deleted` (anonymize PII). `Locked` expires automatically, `Suspended` and `Inactive` need an admin.
- Only `Active` may authenticate.

**Signing/encryption key:** `Generated → Active → Retiring → Retired → Destroyed`, with `Revoked` reachable from `Generated|Active|Retiring`.
- Exactly one `Active` key per `(organization, purpose, algorithm)`.
- `Retiring` keys stay in JWKS until `max(token lifetime) + clock skew`. `Retired` is removed from JWKS.
- `Revoked` is removed from JWKS **immediately**, and tokens signed by it are rejected (by `kid` deny-list in the validator, and the resource server must refresh JWKS, so an introspection fallback is documented).
- Rotation default: signing every 90 days, activation overlap 24 h, retention for validation = longest token lifetime + 1 h **(proposed)**.

**Session:** `Active → Idle-Expired | Expired | Revoked`. A revoked session never returns to Active (BR-013). A new login creates a new session.

**Refresh-token family:** `Active → Rotated(each use) → Revoked(family on reuse)`. Replay of a rotated token revokes the whole family and the linked session, emits a `security.refresh_reuse_detected` event.

**Application:** `Active ⇄ Disabled → Deleted`. `Deleted` is terminal; the row and its `client_id` stay until the organization is erased.

**Application credential:** `Active → Expiring(grace) → Expired | Revoked`. At most two valid secrets during rotation (overlap window, default 24 h **(proposed)**).

**Device registration:** `Pending → Approved ⇄ Suspended → Revoked`; `Pending → Rejected | Expired`. `Revoked` is terminal (a new enrollment is needed).
- Only an `Approved` device can satisfy a device proof. `Suspended` is reversible by an administrator and keeps the registration; `Revoked` also revokes the device's sessions and refresh-token families immediately.
- `Pending` expires after 72 h **(proposed)**. A device cannot approve its own registration. Deleting the user deletes the registrations (ADR-018).

**Policy version:** `Draft → Tested → Published → Superseded`. Rollback re-publishes an earlier version as a new version (history is immutable).
