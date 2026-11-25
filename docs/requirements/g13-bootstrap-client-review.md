# G-13 review: what the bootstrap client can do

**Date:** 2026-11-25. **Method:** reading the code and specs. **Not reproduced by a running attack** (no container engine was available).

**Update, 2026-11-25:** the owner accepted the recommendations, and all three routes are fixed in code (FR-APP-008, step-up for mail settings and user lifecycle, last-owner protection); the bootstrap client is removed. Verified on 2026-11-25 with the isolation tests and the Compose checks on Docker Desktop; what remains is in the gap register. The text below describes the code as reviewed, before the fixes.

## Scope
The bootstrap client is an `m2m` client with scope `admin` that holds `organization-owner` of the Platform Organization. It never satisfies step-up and holds no platform role.

**Refused to it:** commands that need step-up (role assignment, custom roles, client-secret rotation and revocation, MFA reset, platform administrators, organization lifecycle, key revocation) and every permission that only platform roles hold (for example creating organizations or rotating keys). `PATCH` on a user cannot change email or phone. The Account Portal client cannot be changed.

Those limits do **not** keep it away from human accounts. The three routes below need no step-up. Routes 1 to 3 also apply to people in any organization, so they are not only bootstrap problems.

## Route 1: any application can ask for a person's admin token (critical)
**What the code does**
- `app.create` and `app.update` need no step-up. Any scope name is accepted, including `admin`, and the caller sets `firstParty` and the redirect URIs (`Applications.cs`, `OAuthApplication.Create`).
- The authorization endpoint checks that the application allows the scope and is first-party (`ValidateClientPolicy`). Nothing restricts who may receive `admin`.
- A first-party application gets no consent screen. With a live session (cookie `SameSite=Lax`, so a normal link sends it) a code is issued at once (`ProtocolEndpoints.AuthorizeAsync`).
- The token carries the user's id, `amr` and `auth_time`, with the admin audience. The admin API checks scope and audience, not which application asked (`AdminBearer`).

**Consequence.** Whoever holds `app.create` can register a public client with scope `openid admin` and a redirect URI of their own; whoever holds `app.update` can change the redirect URIs of an existing one. If an administrator opens a link they prepared, the code goes to them, and since they chose the PKCE verifier they can exchange it. The token acts as that administrator. The link can also ask for a fresh sign-in (`prompt=login`) on the genuine login page; for a user with MFA the token should then pass step-up for 300 seconds.

- **Bootstrap client:** can obtain the platform owner's token.
- **Any organization:** `app-admin` can obtain an `organization-owner`'s token. This is the escalation AB-14 forbids.

**Evidence level (at the time of the review).** The legitimate half runs on the real stack: `scripts/compose-mfa-check.py` has the bootstrap client create such a client, and the owner signing in through it gets an admin token that passes step-up. The hostile half differs only in who controls the redirect URI and who sends the link.

## Route 2: redirecting an organization's mail (high)
- `notification.settings.update` needs no step-up and accepts any SMTP host. The organization's override replaces the platform server for all its mail (`SmtpNotificationChannel`).
- The holder can point it at their own server, request a password reset for any user of that organization, and read the link.

**Consequence.** The bootstrap client can take over the password of a platform administrator. Not checked: whether a reset leaves MFA fully in force. If it does, an owner who has enrolled is still protected by the second factor; one who has not enrolled yet could be taken over, since the attacker would enrol.

**Related, partly checked:** `notification.template.update` also needs no step-up. The save-time scan restricts variables, filters and tags; no restriction on literal links was found in it. Rendering and sanitising were not reviewed.

## Route 3: disabling the only owner (high)
- `user.suspend`, `user.deactivate` and `user.archive` need no step-up, and the handler has **no last-owner check** (`UserStatusHandlers.ChangeAsync`). The checks that exist cover removing role assignments and changing platform administrators, not the user's status.
- Only an `Active` user may sign in, and leaving `Active` ends their sessions and tokens.

**Consequence.** The bootstrap client can lock out the only platform owner, against FR-PLT-003 ("platform owner count ≥ 1 at all times"). In any organization a `security-admin` can disable the last `organization-owner`.

`user.unlock` also needs no step-up and clears the lockout counter, which weakens the brute-force limit against any user.

## Other reach (lower, not analysed further)
`user.create` (an Active user with a chosen password, without roles); `app.update` (deactivate applications, drop an application's MFA requirement, set a back-channel logout address: server-side request protection not reviewed); `organization.settings.update` (which settings are enforced was not reviewed).

## What this means for a narrower bootstrap role
Narrowing the role is not enough. To make the first sign-in possible the client needs `app.create`, and `app.create` alone gives route 1.

**Proposal (needs the owner's decision):**
1. Only clients that the **platform** provisions may receive the `admin` scope in a user sign-in. Organization administrators cannot add it to an application that signs users in, or change such a client's redirect URIs. Machine clients with scope `admin` stay: they act as themselves, with only the roles assigned to them.
2. Setup provisions the first admin sign-in client itself, with a redirect URI set in the installation's configuration.
3. The bootstrap client then needs no role. Either it is removed, which also removes the bootstrap secret (this changes FR-PLT-001 and AS-PLT-17/18), or it keeps only the right to be replaced.

Consequence of rule 1: a tenant cannot register its own admin web application until a controlled way to approve one exists. `scripts/compose-mfa-check.py` and the Compose guide would use the provisioned client.

**Routes 2 and 3 need their own fixes whatever happens to the client:** step-up for changing mail settings and templates; step-up for ending another user's access, and refusing to disable the last `organization-owner` or platform owner.
