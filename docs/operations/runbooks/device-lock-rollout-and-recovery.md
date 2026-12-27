# Runbook: Device lock rollout and lockout recovery

> **Partly built (2026-12-26).** Organization-wide device lock works: registration, approval by an administrator, an enrollment code or (with `approvalMode: existing-device`) another approved device of the person, `off`/`monitor`/`enforce`. A waiting request is mailed to the person and to the security administrators, or the owners when nobody holds that role. **Not built:** lower-scope policies and Console screens (every step below is an admin API call). Read section C before you enforce.

- **Trigger:** an administrator plans to switch device lock to `enforce`; or people cannot sign in with `device_not_authorized`; or a device is lost or stolen.
- **Roles:** organization owner, organization administrator or security administrator (policy); they and unit administrators (approvals). A database operator for section C.
- **Related:** spec 011 (FR-SES-005..012), ADR-019, `docs/architecture/state-machines.md` (Device registration).
- **Last reviewed:** 2026-12-27 (steps A and D run by `scripts/compose-device-check.py`; section C's statement is run by `scripts/compose-device-reset-check.py`, with a role that stands in for the production owner)

## A. Safe rollout to `enforce`
1. Switch to `monitor`: `PUT /admin/v1/organizations/{id}/device-policy` with `{"mode":"monitor","approvalMode":"admin","maxDevicesPerUser":3}` and the `If-Match` of a `GET` (step-up). People are let in as before, and are offered to register their browser.
2. **At least two administrators register a browser each** (two each is better) and have them approved: `GET .../users/{userId}/devices`, then `POST .../devices/{deviceId}:approve`.
3. Let everyone else register and approve their requests. A request nobody decides expires after 72 hours. `GET /admin/v1/organizations/{id}/reports/device-readiness` lists the active people who have no approved device yet (and whether a request of theirs is waiting): they are the ones `enforce` would shut out. It names at most 1000; `total` counts all.
4. Switch to `enforce`, with a `reason`. It is refused unless the person asking has an approved device. It takes effect at once: every session that is on no approved device stops, and its refresh tokens with it. Access tokens already issued last until they expire (at most 10 minutes).

**Letting people approve their own devices** (`"approvalMode":"existing-device"`): a person signs in on an approved browser, opens the Account Portal, *My devices*, and approves the waiting one. It is off unless chosen (`admin` is the default), because whoever learns a password can register a browser and then ask its owner to approve it. Tell people to approve only a device they are signing in on at that moment. Administrators and enrollment codes keep working in this mode.

## B. People cannot sign in
1. Look for `device.access_denied` records for the person, and at their devices.
2. **New or replaced browser, or site data cleared:** they sign in, register it, and an administrator approves it after verifying the person out of band. Never approve on the request alone. If they are at the limit, revoke an old device first.
3. **Many people blocked:** `PUT` the policy back to `monitor` (step-up). It takes effect for new requests immediately.
4. A suspended device is refused until reinstated; a revoked one needs a new registration.

## C. Administrators locked out
1. Another administrator with an approved browser approves the new one (preferred).
2. If **no** administrator can sign in, the platform returns the organization to `monitor` (FR-SES-015). It needs three platform administrators, each with a sign-in of the last five minutes:
   - one asks: `POST /admin/v1/organizations/{id}/device-policy-resets` `{"reason": "...", "ticketReference": "..."}`;
   - two others approve within 24 hours, at least one a platform owner: `GET` the same path for the id, then `POST .../device-policy-resets/{resetId}:approve`.
   The organization's owners are mailed at the request and at the change. Check who is asking before you approve: the change lets a password (and second step) alone sign in again. Then sign in, register, approve and enforce again.
3. For the **Platform Organization** itself, or with fewer than three platform administrators, there is no way back through the API. A database operator runs, **as the PostgreSQL superuser** (`postgres` in `deploy/production`):
   `UPDATE sessions.device_policies SET mode = 'monitor', row_version = row_version + 1, updated_at = now() WHERE organization_id = '<id>' AND scope_type = 'organization';`
   **Do not use `synvro_migrator`:** although it owns the table, in a production install it has no `BYPASSRLS`, so the statement reports `UPDATE 0`, without an error, and nothing changes. Check that it reports `UPDATE 1`.
   This writes **no audit record**: record who did it, when and why, outside the product.

## D. Lost or stolen device
1. Revoke it (the person with `DELETE /account/v1/devices/{id}`, or an administrator with `:revoke`). Its sessions and refresh-token families end at once; access tokens already issued expire within their lifetime.
2. If the password may be exposed too, end the person's other sessions and force a password reset and MFA re-enrollment.

## Verification
- After `enforce`: a browser that is not approved gets no session; an approved one signs in without being asked anything.
- After revoking a test device: its next refresh fails.
- Policy changes and device decisions are in the audit log with the actor; no key appears in logs.
