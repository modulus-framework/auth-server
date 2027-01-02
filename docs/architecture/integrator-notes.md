# Notes for integrators

What an application or API that uses Synvro has to know and cannot read from the OpenAPI files alone. Only facts that are built and checked are listed, each with where it comes from. Gap G-46 asked for the first two. Last updated 2026-12-26.

## When a person's account is deleted
- **An application that registered a back-channel logout address** is told when a person's live session ends because the account was deleted: the web host signs a logout token and sends it, once, within a run or two of the Worker (spec 004 AS-USR-54). Deletion does not wait for it.
- **An application without a back-channel logout address is not told.** It keeps its own session for that person until that session ends by itself. If your application keeps people signed in for long, register a logout address (`PUT .../applications/{id}/backchannel-logout`) so that it can end the session at once. Sessions and tokens at Synvro itself end in any case.

## Data export of a person
- The export a person downloads in the Account Portal holds the person's own data. Its `activity` section is the person's sign-in and account events, **newest first, at most 1,000** (`AuditPersonalData`); for a very active account older events are not in it. Records hold ids only: no network address and no event data.
- An export is built when it is downloaded and is available for 24 hours; a person may ask five a day (spec 004, FR-USR-009).

## Errors from the authorization endpoint
- Once the `client_id` and the exact registered `redirect_uri` are accepted, an error comes back to that address as `error`, `error_description`, `state` and `iss`. Handle it on your callback. `request` and `request_uri` are not supported (`request_not_supported`, `request_uri_not_supported`).
- An unknown client, an unregistered `redirect_uri` or a rate limit is shown on the Synvro page and is never redirected.

## PKCE and signing algorithms
- Send PKCE (`S256`). Only a confidential web application that an administrator registered without it (`requirePkce: false`) may leave it out.
- ID tokens and logout tokens are `ES256`, or `RS256` if the application chose it. The JWKS holds a key of each: pick by `kid`. Access tokens are always `ES256`.

## Roles, permissions and groups in tokens

Ask for the scopes `roles`, `permissions` or `groups` (the application must be allowed them). The claims of the same names are in the access token, the ID token and userinfo, always as arrays.

- They hold your organization's own data: custom role names (held directly, through a group, or as the parent of one held), registered application permissions, and group names including the groups around them. Synvro's built-in roles and admin permissions are never listed.
- A claim with no values is absent. A claim with more than 100 values is left out too, and `claims_omitted` names it: then ask the evaluate API. Do not treat that as "holds nothing".
- The values are read when a token is issued or userinfo is read. A removed role stays in an access token already issued until it expires.
- Group names are unique only among siblings, so two groups with one name appear once. Renaming a role or group changes the value you compare.
- Machine clients (client credentials) get none of these claims.
- `roles`, `permissions` and `groups` can no longer be a resource's scope. A resource that already has one of these as a scope must drop it before it can be saved again.

## How strong a sign-in was (`acr`)

Access and ID tokens carry `acr`: `urn:synvro:acr:sf` (one factor) or `urn:synvro:acr:mfa` (two or more). Send `acr_values=urn:synvro:acr:mfa` to ask for the second factor; a person without one enrols it at sign-in, and with `prompt=none` you get `login_required`. The first value Synvro knows decides, so `sf mfa` accepts a password. **Always check the `acr` of the token you receive:** the parameter is part of a request the browser can change. `phr` is never claimed yet.

## Authenticating with a key instead of a secret (`private_key_jwt`)

- An administrator registers the public key (RSA 2048 bits or more, or EC P-256). Send `client_assertion_type=urn:ietf:params:oauth:client-assertion-type:jwt-bearer` and `client_assertion` to the token, introspection or revocation endpoint, and no secret.
- Header: `typ` must be `client-authentication+jwt` (many libraries send `JWT` by default, which is refused), `alg` `ES256`, `RS256` or `PS256`, and `kid` if you gave the key one.
- Claims: `iss` and `sub` are your client id, `aud` is the issuer (not the token endpoint), `exp` at most 5 minutes ahead, and a new `jti` for every request.
- To rotate, register the new key, switch, then revoke the old one. A JWKS URI is not supported.

## Scopes must be registered

Since 2026-12-28 an application or a resource can only be **newly** given a scope that is built in or registered (`POST /admin/v1/organizations/{id}/scopes`, or Console → Scopes); otherwise 422 `application.scope_unknown` or `resource.scope_unknown`. A script that invents a scope while creating an application has to create the scope first. Names held before the upgrade were registered by the migration. A scope that an application or resource holds cannot be deleted (409 `scope.in_use`). Token requests are unchanged.

## Scopes that require consent

An administrator can mark a registered scope "consent required". A person is then asked to approve it on the consent screen **also by applications that otherwise never show one** (`implicit` mode, first-party included), at the next authorization request after the flag is set.
- The person may refuse the scope: the tokens then lack it. **Read the `scope` of the token response or token; do not assume every requested scope was granted.**
- With `prompt=none` and no approval the answer is `consent_required`: send the person through an authorization request without `prompt=none`.
- Refresh tokens already issued keep the scope until they end; revoke the consent to end them sooner. Client credentials and the platform's own sign-in clients are not affected.

## Scopes that require a permission

An administrator can restrict a registered scope to people who hold one of some registered permissions. Others get tokens **without** the scope (no error), at authorization and at every refresh, so check the granted `scope`. A scope lost at a refresh comes back only with a new authorization. Client credentials are not checked. The restriction limits which tokens carry a scope; your API still decides what a request may do.

## Claims added by scopes

A registered scope can map claims: a user attribute or a fixed text, number or boolean. When the scope is granted they are in the access token, the ID token and userinfo, with their JSON type.
- **Treat every mapped claim as optional.** A person without the attribute gets no claim, and a client credentials token carries the fixed values only.
- They are read at every issue: a changed attribute or mapping is seen at the next refresh, not in tokens already issued.
- An attribute releases personal data to the application and to every API the access token is sent to. Adding a mapping to a scope does not ask people who already consented.
- An organization has at most 30 mappings. Long values make large tokens; servers commonly limit a request's headers to 8 to 32 KB.

## Deleted applications

`DELETE .../applications/{id}` needs the application to be disabled first and a recent sign-in. The application then answers 404 and its `clientId` cannot be registered again. A resource whose `introspectionClientId` named it must name another before it can be saved.

## Access tokens and revocation
- An access token lives **10 minutes**. An API that only checks the signature and `exp` accepts a token until then, also after the person was signed out or the token was revoked. For operations where that is not acceptable use `Synvro.ResourceServer` with introspection (`src/ResourceServer/README.md`, FR-OID-010).
- A token carries `aud` when its scopes belong to a registered resource. Introspection of such a token is answered only to the resource's linked confidential client. A token **without** `aud` is introspected by its own client only (AS-OID-25).

## When a sign-in or a refresh is refused because of units and groups

- **The application requires an assignment** (FR-APP-004): someone in none of its groups gets `access_denied` at the authorization endpoint, and `invalid_grant` when a code or refresh token is exchanged after they were taken out.
- **The person's unit requires two-step verification** (FR-ORG-005): a session without a second step is sent to sign in again (`login_required` with `prompt=none`), and a refresh token from such a session gets `invalid_grant`.

Treat `invalid_grant` on a refresh as "sign in again", not as an error to retry. Access tokens already issued stay valid until they expire.

## Device lock

- An organization may require an approved device (spec 011). Your application sees nothing new at sign-in: the check is on Synvro's own pages, before the authorization code is issued. With `prompt=none`, a person whose session is on no approved device gets `login_required`.
- A refresh token can stop working at any moment: when the organization starts enforcing, or the person's device is suspended or revoked. You get `invalid_grant`; send the person to sign in again.
- Access tokens already issued stay valid until they expire (10 minutes). Device lock applies to people, not to `client_credentials`.

## Browser applications and CORS
A single-page application on its own origin can call the issuer with script when an **active application of the organization lists that origin** (`PUT .../applications/{appId}/origins`, or `allowedOrigins` at registration). The origin is exactly `scheme://host[:port]` in lower case: https (http only for localhost), no path, no wildcard, no default port. It is allowed for **discovery, keys, `/connect/token`, `/connect/userinfo` and `/connect/revoke`** only; not for introspection, authorization, logout or the admin API. The answer names your origin (never `*`), allows no cookies (`Access-Control-Allow-Credentials` is never sent), takes only `Authorization` and `Content-Type` as request headers, and is cached by the browser for 10 minutes. Because a preflight carries no client id, **every active application of the organization shares the list**: an origin registered for one application may call the endpoints on behalf of any other (the client still has to authenticate or hold a valid code and verifier). Remove an origin and it stops working at the next request.

## Limits you may meet (429 with `Retry-After`)
| Where | Limit | Counted |
|---|---|---|
| `/connect/token` | 60 a minute | per confidential client (after its secret is checked); per client and address for a public one |
| `/connect/authorize` | 120 a minute | per address, per organization |
| `/connect/introspect` | 600 a minute | per confidential client |
| Admin API | 600 a minute | per principal (a user or a client application) |
| Admin API | 3,000 a minute | per organization, all principals together (an operator may change it) |
| Failed client authentication (token, introspection and revocation endpoints together) | 10 failures a minute and 30 in 10 minutes for one client id from one address; 30 and 90 for one address | per organization; a used-up limit answers 429 even to the right secret (spec 007 section 9, AB-10) |

Fixed one-minute windows, shared between instances; while the counters are down each instance allows half (`docs/operations/deployment.md`, "Sign-in rate limits" and "Admin API request limits"). Do not retry before `Retry-After`.

## Sign-in through an external provider
An organization may let people sign in with Google, Microsoft Entra ID, another OpenID Connect provider or another Synvro. Nothing changes for your application: you get the same tokens from Synvro. Two things differ in them: `amr` holds `fed` where it would hold `pwd`, and the subject is the person's Synvro id, never the provider's.

