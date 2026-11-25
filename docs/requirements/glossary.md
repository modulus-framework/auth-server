# Glossary

> Terminology follows Casdoor: the tenant is an **Organization** and its optional sub-boundary is a **Unit** (ADR-021, BRS-v1.1 A-17). The frozen BRS v1.0 says "realm" for the tenant and "organization" for the sub-boundary. Id prefixes `RLM` (organization) and `ORG` (unit) are kept for traceability.

| Term | Definition |
|---|---|
| **Organization** | An isolated identity environment (users, applications, policies, keys, branding, federation, audit). Resolved from the request hostname. |
| **Platform Organization** | The organization that authenticates platform administrators and the Identity Console. A real organization, not a special case in code. |
| **Customer Organization** | An organization created for a customer or business unit. |
| **Unit** | Optional boundary inside one organization containing members and groups. Never crosses organizations. |
| **Issuer (`iss`)** | The unique HTTPS URL identifying an organization as an OpenID provider; equals `https://<organization-host>/`. |
| **Application / Client** | A registered OAuth/OIDC relying party or resource server. `client_id` is unique per organization. |
| **Resource / Audience** | An API identified by an `aud` value; scopes map to resources. |
| **Scope** | Protocol-level permission an application may request. Not a substitute for resource-level authorisation. |
| **Permission** | `<resource>.<action>` string used by RBAC (e.g. `orders.read`). |
| **Role** | Named set of permissions; scoped to organization, unit or application. |
| **Control plane** | Admin API and Console operations on identity configuration (distinct from end-user authentication). |
| **Organization guard** | Non-overridable isolation check performed before any policy evaluation. |
| **Policy (ABAC)** | Versioned JSON condition tree evaluated by the policy engine; deny-by-default. |
| **BFF** | Backend-for-frontend: server component holding the OIDC session so browser code never holds tokens. |
| **Step-up** | Demand for stronger or more recent authentication (e.g. `max_age`, MFA) for a sensitive action. |
| **ACR / AMR** | Authentication context class reference / methods reference claims describing how the user authenticated. |
| **Token family** | Chain of refresh tokens descended from one grant; reuse of a rotated token revokes the family. |
| **Reference token** | Opaque access token validated by introspection (revocable immediately). |
| **JWKS** | JSON Web Key Set publishing public signing keys. |
| **`kid`** | Key identifier carried in JWT headers and JWKS. |
| **Key states** | Generated → Active → Retiring → Retired → Destroyed; Revoked from any pre-retired state. |
| **Break-glass** | Time-boxed, dual-approved, audited access grant to organization user data for platform staff. |
| **Outbox** | Table written in the same transaction as a change, drained by a dispatcher to deliver side effects at least once. |
| **Tombstone** | Minimal record retained after deletion (id, timestamps) so references and slug reservations stay valid. |
| **RLS** | PostgreSQL row-level security. |
| **EARS** | Easy Approach to Requirements Syntax: "When …, the system shall …". |
| **FR / AS / AB / NFR** | Functional requirement / acceptance scenario / abuse case / non-functional requirement identifiers. |
| **R1, R1.1, R2, R3** | Release identifiers defined in `release-roadmap.md`. |
| **ADR** | Architecture decision record. |
| **Spike** | Time-boxed experiment answering a named architectural question. |
| **SDD** | Spec-driven development: spec → clarify → plan → tasks → implement. |
