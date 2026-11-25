# Business Requirements Specification (BRS) — ORIGINAL BASELINE v1.0

> **Status: frozen baseline.** This file is BRS v1.0 (19 November 2026) as received, converted to Markdown (wording and requirement IDs unchanged; the navigation tree and logical-architecture diagrams are re-typeset as compact text). Do not edit.
> Corrections and amendments live in [`BRS-review.md`](BRS-review.md) and [`BRS-v1.1.md`](BRS-v1.1.md).
> Requirement IDs in this file (PLT-, RLM-, USR-, SEC-, BR-, AC-) are the source keys for [`traceability.csv`](traceability.csv).

## Synvro Identity — Open-Source Custom Identity & Access Management Platform

100% Open-source implementation. A self-hosted, multi-realm Identity and Access Management (IAM) platform.

Business Requirements Specification · Version 1.0 · 19 November 2026

| Document property | Value |
|---|---|
| Product | Synvro Identity |
| Document type | BRS |
| Architecture | Modular Monolith |
| Backend | ASP.NET Core |
| Frontend | React.js + TypeScript |
| Database | PostgreSQL |
| Identity protocol | OpenIddict |
| Deployment | Self-hosted |
| Licensing objective | No paid runtime dependencies |
| Target users | SaaS providers, enterprises, developers |

---

## 1. Executive summary

Synvro Identity will be a reusable, self-hosted Identity and Access Management platform designed to provide centralized authentication, authorization, user management, application management, security management and identity federation.

The platform will be developed entirely using open-source technologies and custom application code.

It will use OpenIddict as its OAuth 2.0 and OpenID Connect protocol engine, rather than developing these security protocols from scratch.

Unlike a basic authentication server, Synvro Identity will provide a complete administrative experience comparable in functionality to enterprise IAM platforms.

The platform will support:
- Multiple independent realms.
- User and organization management.
- Centralized authentication.
- OAuth 2.0 and OpenID Connect.
- Application/client registration.
- Single Sign-On (SSO).
- Role-Based Access Control (RBAC).
- Attribute-Based Access Control (ABAC).
- Multi-Factor Authentication (MFA).
- Passwordless authentication and passkeys.
- External identity federation.
- Session and device management.
- Signing and encryption key management.
- Security monitoring and audit trails.
- Automated user provisioning.
- Enterprise identity federation.
- Customizable login and account experiences.

### 1.1 Primary objective

Build an IAM platform that can be reused by:
1. Synvro's own applications.
2. ERP and manufacturing systems.
3. SaaS applications.
4. Enterprise applications.
5. Third-party applications using standard identity protocols.

### 1.2 Core principles

| Principle | Requirement |
|---|---|
| Open-source first | Avoid proprietary dependencies |
| Self-hosted | Customer controls infrastructure and data |
| Multi-realm | Support multiple isolated identity environments |
| Standards-based | OAuth 2.0, OIDC, SAML 2.0, SCIM 2.0 |
| Extensible | New modules and providers can be added |
| Secure by design | Security controls must be built into the architecture |
| Customizable | Branding, login flows and policies |
| No vendor lock-in | No mandatory commercial components |
| Production-ready | Monitoring, backup, recovery and operational controls |

---

## 2. Licensing and technology requirements

This is a strict project requirement.

All software dependencies must be usable without purchasing a commercial license.

Open-source dependencies must be reviewed for their actual license conditions, particularly if Synvro is distributed to customers.

| Component | Technology | License / status |
|---|---|---|
| Backend framework | ASP.NET Core | MIT |
| Identity protocol | OpenIddict | Apache 2.0 |
| ORM | Entity Framework Core | MIT |
| Database | PostgreSQL | PostgreSQL License |
| Cache | Redis-compatible Valkey | BSD 3-Clause |
| Frontend | React | MIT |
| Frontend language | TypeScript | Apache 2.0 |
| UI components | Radix UI | MIT |
| CSS framework | Tailwind CSS | MIT |
| Secret management | OpenBao | MPL 2.0 |
| Passkey library | fido2-net-lib | MIT |
| TOTP | Otp.NET | MIT |
| Authorization policy | Custom RBAC/ABAC initially | Custom |
| Advanced policy engine | Open Policy Agent | Apache 2.0 |
| Reverse proxy | HAProxy / Nginx | Open-source editions |
| Logging | Serilog | Apache 2.0 |
| Telemetry | OpenTelemetry | Apache 2.0 |
| Metrics | Prometheus | Apache 2.0 |
| Dashboard | Grafana OSS | AGPL 3.0 |
| Container runtime | Docker Engine / Podman | Open-source licensing |

The technology list is a proposed baseline, not a blanket license guarantee. Every dependency and version must undergo a license review before approval. In particular, Redis, Grafana and other projects have multiple editions or licensing conditions.

### 2.1 Cost policy

The software licensing cost for the core platform must be zero.

The following operational expenses are outside this requirement:
- VPS and cloud infrastructure.
- Domain registration.
- Email and SMS delivery.
- Hardware security modules, if purchased.
- Commercial support, if voluntarily purchased.

No feature may require an RSK commercial license, AdminUI license, Enforcer license, Key Rotation license or paid Passkeys/SCIM/SAML component.

---

## 3. Stakeholders and user roles

The system must support the following administrative and end-user roles.

| Role | Description |
|---|---|
| Platform Owner | Owns and controls the entire Synvro Identity installation |
| Platform Administrator | Manages platform-level settings and realms |
| Realm Owner | Owns an individual realm |
| Realm Administrator | Manages a realm's users and configuration |
| Security Administrator | Manages security policies and monitoring |
| Application Administrator | Manages OAuth/OIDC applications |
| Organization Administrator | Manages users and groups within an organization |
| End User | Authenticates and manages their own account |
| Application / Service | Machine identity used for service-to-service authentication |
| External Identity Provider | External OIDC or SAML identity source |
| Auditor | Read-only access to authorized audit information |

### 3.1 Role hierarchy

- Platform roles operate across the installation.
- Realm roles operate only within their assigned realm.
- Organization roles operate only within their authorized organization.
- Application roles operate within the application's authorized management boundary.
- End users manage only their own permitted account information.

The system must not assume that a role in one realm automatically grants access to another realm.

---

## 4. Multi-realm management

**Core requirement.** Multi-realm support is one of the most important features of Synvro Identity.

A realm represents an independent identity environment containing its own users, applications, authentication policies, branding, federation configuration and security settings.

### 4.1 Realm types

| Realm type | Purpose |
|---|---|
| Platform Realm | Internal platform administration |
| Customer Realm | Independent customer identity environment |
| Organization | Optional organizational boundary within a realm |

A realm is not necessarily a separate database. The initial implementation may use a shared PostgreSQL database with strict logical isolation and realm-aware queries.

### 4.2 Realm management features

- Create realm.
- Update realm.
- Activate/deactivate realm.
- Suspend realm.
- Archive realm.
- Delete realm.
- Configure realm name and slug.
- Configure realm-specific domain.
- Configure issuer.
- Configure login branding.
- Configure email settings.
- Configure authentication policies.
- Configure password policies.
- Configure MFA policies.
- Configure external identity providers.
- Configure applications.
- Configure allowed origins.
- Configure realm-specific signing and encryption keys.
- Configure session lifetime.
- Configure user registration policies.
- Configure account recovery policies.

### 4.3 Realm identification

The realm must be resolved using the incoming hostname.

| Hostname | Realm |
|---|---|
| auth.synvro.com | Platform authentication |
| acme.auth.synvro.com | Acme realm |
| demo.auth.synvro.com | Demo realm |

These are configurable deployment defaults, not permanent architectural decisions.

Requirements:
1. Realm must be resolved before authentication.
2. Unknown realms must not fall back to another realm.
3. Disabled realms must reject authentication.
4. Realm identifiers must not be trusted from request bodies.
5. Issuer must be unique and consistent per realm.
6. Redirect URIs must be validated against the registered application.
7. Cross-realm access must be denied unless an explicitly authorized federation workflow permits it.

### 4.4 Realm isolation

The following data must be isolated by realm:
- Users.
- Credentials.
- Organizations.
- Groups.
- Applications.
- Roles.
- Permissions.
- Consents.
- External identity providers.
- Sessions.
- Tokens and authorizations.
- Security policies.
- Audit records.
- Branding and templates.

Realm isolation must be enforced in application services and data access. PostgreSQL row-level security may provide an additional defense-in-depth layer.

---

## 5. Functional requirements

The following requirements define the complete functional scope.

Priority definitions:
- **P0**: Mandatory for initial production release.
- **P1**: Required for the first enterprise release.
- **P2**: Advanced or future capability.

### 5.1 Platform administration module

The platform administration module provides global control over the installation.

| ID | Requirement | Priority |
|---|---|---|
| PLT-001 | Platform administrator login | P0 |
| PLT-002 | Dashboard with platform statistics | P0 |
| PLT-003 | Manage all realms | P0 |
| PLT-004 | Manage platform administrators | P0 |
| PLT-005 | Configure global system settings | P0 |
| PLT-006 | Configure platform security policies | P0 |
| PLT-007 | View global audit logs | P0 |
| PLT-008 | Monitor authentication activity | P1 |
| PLT-009 | Monitor active sessions | P1 |
| PLT-010 | Manage global signing-key policies | P0 |
| PLT-011 | Configure email and SMS providers | P0 |
| PLT-012 | Configure system maintenance mode | P1 |
| PLT-013 | View system health and component status | P1 |
| PLT-014 | Manage platform feature flags | P1 |
| PLT-015 | Export platform configuration | P1 |
| PLT-016 | Restore platform configuration | P1 |

### 5.2 Realm management module

| ID | Requirement | Priority |
|---|---|---|
| RLM-001 | Create realm | P0 |
| RLM-002 | Update realm information | P0 |
| RLM-003 | Activate/deactivate realm | P0 |
| RLM-004 | Suspend realm | P0 |
| RLM-005 | Archive realm | P1 |
| RLM-006 | Configure realm hostname | P0 |
| RLM-007 | Configure issuer URL | P0 |
| RLM-008 | Configure realm branding | P1 |
| RLM-009 | Configure realm-specific email settings | P1 |
| RLM-010 | Configure password policies | P0 |
| RLM-011 | Configure MFA policies | P0 |
| RLM-012 | Configure session policies | P0 |
| RLM-013 | Configure user registration policies | P0 |
| RLM-014 | Configure external identity providers | P1 |
| RLM-015 | Configure realm signing keys | P0 |
| RLM-016 | Configure realm encryption keys | P0 |
| RLM-017 | Configure allowed origins | P0 |
| RLM-018 | Configure account recovery policies | P0 |
| RLM-019 | View realm activity and statistics | P1 |
| RLM-020 | Export and import realm configuration | P1 |
| RLM-021 | Prevent reserved realm slugs | P0 |
| RLM-022 | Reserve deleted realm slugs for a configurable period | P1 |

### 5.3 User management module

This module will provide a complete user lifecycle management system.

**User profile management**
- Create user.
- Update user.
- View user.
- Activate/deactivate user.
- Suspend user.
- Delete user.
- Restore user where permitted.
- Search and filter users.
- Import users.
- Export users.
- Manage profile pictures.
- Manage user metadata.
- Manage user attributes.
- Manage custom user fields.
- Manage preferred language and timezone.

**Account management**
- Username management.
- Email management.
- Phone number management.
- Email verification.
- Phone verification.
- Password change.
- Password reset.
- Password expiration policies.
- Password history.
- Password recovery.
- Account lockout.
- Account unlock.
- Account expiration.
- Account deletion.
- Account anonymization where legally required.

**User status**

| Status | Description |
|---|---|
| Pending | Registration awaiting verification or approval |
| Active | Account can authenticate |
| Inactive | Account disabled by authorized administrator |
| Locked | Temporary or policy-based authentication restriction |
| Suspended | Account blocked by administrative action |
| Archived | Account retained but not available for normal use |
| Deleted | Account deletion workflow completed |

**User management requirements**

| ID | Requirement | Priority |
|---|---|---|
| USR-001 | Self-registration | P0 |
| USR-002 | Administrator-created users | P0 |
| USR-003 | User profile management | P0 |
| USR-004 | Email verification | P0 |
| USR-005 | Phone verification | P1 |
| USR-006 | Password reset | P0 |
| USR-007 | Password change | P0 |
| USR-008 | Account lockout | P0 |
| USR-009 | User suspension | P0 |
| USR-010 | User import/export | P1 |
| USR-011 | Custom user attributes | P1 |
| USR-012 | User search and filtering | P0 |
| USR-013 | User account deletion | P0 |
| USR-014 | User profile self-service | P0 |
| USR-015 | User account activity history | P1 |
| USR-016 | Multiple verified emails/phones | P2 |
| USR-017 | Bulk user operations | P1 |
| USR-018 | User approval workflow | P1 |

### 5.4 Organization and group management module

The system must support organizations inside each realm.

An organization can contain multiple users and groups.

Features:
- Create organization.
- Update organization.
- Activate/deactivate organization.
- Organization hierarchy.
- Organization administrator.
- Organization membership.
- User invitation.
- User removal.
- Group creation.
- Group modification.
- Group deletion.
- Group membership.
- Nested groups, if enabled.
- Group-based application assignment.
- Group-based role assignment.
- Organization-level security policies.

Example:

```
Acme Realm
│
├── Acme Manufacturing
│   ├── Management
│   ├── HR
│   ├── Finance
│   └── Production
│
└── Acme Trading
    ├── Sales
    └── Accounts
```

A user may belong to multiple organizations within the same realm, subject to the organization's access policies.

### 5.5 Authentication module

This module manages the complete authentication lifecycle.

**Supported authentication methods**

| Method | Description | Priority |
|---|---|---|
| Username + Password | Traditional login | P0 |
| Email + Password | Email-based login | P0 |
| Phone + OTP | Phone authentication | P1 |
| TOTP | Authenticator application | P0 |
| Email OTP | Email-based verification | P1 |
| SMS OTP | SMS-based verification | P2 |
| WebAuthn / Passkeys | Passwordless authentication | P1 |
| Recovery Codes | Account recovery | P0 |
| External OIDC Login | Google, Microsoft, other providers | P1 |
| SAML Login | Enterprise federation | P2 |

**Authentication workflows**
- Login.
- Logout.
- Single Sign-On.
- Single Logout where supported.
- Reauthentication.
- Remembered browser/device.
- MFA challenge.
- MFA enrollment.
- MFA removal.
- Account recovery.
- Login approval.
- Risk-based authentication.
- Step-up authentication.
- Suspicious login detection.
- Login notification.

**Login flow**

```
User opens application
        ↓
Redirect to Synvro Authentication Server
        ↓
Identify realm and authenticate user
        ↓
MFA / Conditional authentication
        ↓
Issue authorization code
        ↓
Application exchanges code for tokens
        ↓
User authenticated
```

### 5.6 MFA and passkey management module

**MFA features**
- TOTP authenticator registration.
- QR code generation.
- TOTP verification.
- Recovery code generation.
- Recovery code consumption.
- Email OTP.
- SMS OTP.
- MFA enforcement by realm.
- MFA enforcement by application.
- MFA enforcement by user group.
- MFA reset by administrator.
- Trusted-device policies.
- Step-up authentication.
- MFA audit history.

**Passkey features**
- Passkey registration.
- Passkey authentication.
- Multiple passkeys per user.
- Device and authenticator information.
- Credential revocation.
- Credential management.
- User verification.
- Discoverable credentials.
- Resident credential support.
- Recovery workflow.
- Passkey-only authentication policies.

The implementation must use standard WebAuthn/FIDO2 specifications.

### 5.7 OAuth 2.0 and OpenID Connect module

This is the protocol foundation of Synvro Identity.

The system must implement standards-compliant protocol behavior using OpenIddict.

**Required authorization flows**

| Flow | Usage | Priority |
|---|---|---|
| Authorization Code + PKCE | SPA, web and mobile clients | P0 |
| Authorization Code | Confidential web clients | P0 |
| Client Credentials | Machine-to-machine | P0 |
| Refresh Token | Token renewal | P0 |
| Device Authorization | CLI and limited-input devices | P1 |
| Token Exchange | Delegation and token exchange | P2 |

Implicit and Resource Owner Password Credentials grants must not be enabled for new applications.

**Protocol endpoints**

| Endpoint | Purpose |
|---|---|
| /.well-known/openid-configuration | Discovery metadata |
| /connect/authorize | Authorization |
| /connect/token | Token issuance |
| /connect/userinfo | User information |
| /connect/logout | End-session workflow |
| /connect/revocation | Token revocation |
| /connect/introspect | Token introspection |
| /connect/device | Device authorization |
| /connect/verification | Device verification |
| /connect/par | Pushed Authorization Requests, if enabled |
| /connect/jwks | Public key discovery |

The final endpoint paths will be configurable and follow OpenIddict's actual endpoint support and configuration.

**Token management**
- Access tokens.
- ID tokens.
- Refresh tokens.
- Authorization codes.
- Device codes.
- Token expiration.
- Token revocation.
- Refresh token rotation.
- Refresh token reuse detection.
- Token claims customization.
- Token signing.
- Token encryption.
- JWT access tokens.
- Opaque/reference access tokens where supported.
- Token introspection.
- Token storage.
- Token cleanup.
- Token audit history.

**Token configuration.** Administrators must be able to configure:
- Access token lifetime.
- ID token lifetime.
- Refresh token lifetime.
- Authorization code lifetime.
- Device code lifetime.
- Token format.
- Signing algorithm.
- Encryption algorithm.
- Refresh token rotation policy.
- Token revocation policy.
- Allowed scopes.
- Token audience.

The platform must never expose private signing or encryption keys through administrative APIs.

### 5.8 Application and OAuth client management module

This module manages all applications registered with Synvro Identity.

**Application types**
- Server-side web application.
- Single-page application.
- Native desktop application.
- Mobile application.
- Machine-to-machine application.
- Service application.
- API/resource server.

**Features**
- Register application.
- Edit application.
- Delete application.
- Activate/deactivate application.
- Generate client ID.
- Generate client secret.
- Rotate client secret.
- Configure redirect URIs.
- Configure post-logout redirect URIs.
- Configure CORS origins.
- Configure allowed grant types.
- Configure allowed response types.
- Configure allowed scopes.
- Configure consent requirements.
- Configure token lifetimes.
- Configure client authentication methods.
- Configure application-specific policies.
- View application usage.
- View application authentication history.

**Application credentials.** The platform must support:
- Client secrets.
- Private key JWT.
- Mutual TLS where supported.
- Public clients using PKCE.
- Credential rotation.
- Credential expiration.
- Credential revocation.

Client secrets must be stored securely, never displayed again in plaintext after initial creation, and must not be confused with user passwords.

### 5.9 Scope and resource management module

This module defines what applications can request and which APIs they can access.

Scope examples: `openid`, `profile`, `email`, `offline_access`, `orders.read`, `orders.write`, `inventory.read`, `inventory.write`, `reports.read`, `users.manage`.

**Features**
- Create scopes.
- Update scopes.
- Delete scopes.
- Activate/deactivate scopes.
- Define scope descriptions.
- Define display names.
- Assign resources.
- Define scope permissions.
- Assign scopes to applications.
- Configure consent requirements.
- Configure scope claims.
- Configure audience/resource mappings.

Important distinction: OAuth scopes grant protocol-level access rights. They are not substitutes for resource-level authorization inside an ERP application.

### 5.10 Authorization and permission management module

This module provides custom RBAC, ABAC and resource-based authorization.

**RBAC**
- Role creation.
- Role modification.
- Role deletion.
- Role assignment.
- Role hierarchy.
- Multiple roles per user.
- Group-based roles.
- Organization-based roles.
- Application-specific roles.
- Realm-specific roles.

**Permission management.** Example:

```
inventory.read   inventory.create   inventory.update   inventory.delete
orders.read      orders.create      orders.approve     orders.cancel
users.read       users.create       users.update       users.delete
```

**ABAC.** Authorization decisions may depend on:
- User attributes.
- Organization.
- Realm.
- Department.
- Resource attributes.
- Resource ownership.
- Request context.
- Time-based conditions.
- Device trust.
- Authentication strength.

Example:

```
Allow access when:

user.realm_id == resource.realm_id
AND
user.department_id == resource.department_id
AND
user.permissions contains "orders.read"
```

**Policy engine requirements**
- Create policies.
- Update policies.
- Version policies.
- Test policies.
- Publish policies.
- Roll back policies.
- Record policy decisions.
- Evaluate authorization requests.
- Support deny-by-default.
- Prevent cross-realm policy leakage.

The first release will use a custom policy evaluation engine. OPA may be integrated later without making it mandatory.

### 5.11 Session and device management module

Features:
- View active sessions.
- View session creation time.
- View last activity.
- View device information.
- View browser information.
- View approximate location when legitimately available.
- Revoke individual sessions.
- Revoke all sessions.
- Logout from all applications where supported.
- Configure session idle timeout.
- Configure maximum session lifetime.
- Configure concurrent session limits.
- Configure remembered devices.
- Detect unusual sessions.
- Notify users about new logins.

A device identifier must not be treated as proof of device ownership. Browser cookies, IndexedDB and client-generated identifiers can be deleted or manipulated. Device trust must use server-issued enrollment credentials and appropriate cryptographic proof.

### 5.12 External identity federation module

Synvro must act as both:
1. An identity provider for external applications.
2. A relying party/client for external identity providers.

**OIDC federation**
- Register external provider.
- Configure issuer.
- Configure client ID.
- Configure client secret or private-key authentication.
- Retrieve discovery metadata.
- Configure callback URLs.
- Validate external tokens.
- Retrieve external user claims.
- Link external accounts.
- Unlink external accounts.
- Support account provisioning.
- Support provider-specific claim mapping.

**Initial provider targets**
- Google.
- Microsoft Entra ID.
- Another Synvro Identity installation.
- Generic standards-compliant OIDC providers.

Provider-specific integration must use open standards, not paid vendor SDKs where avoidable.

### 5.13 SAML 2.0 federation module

SAML support is a mandatory target for the complete enterprise product, but it is not required for the first production release.

Features:
- SAML Identity Provider.
- SAML Service Provider.
- SP metadata.
- IdP metadata.
- Entity ID.
- Assertion generation.
- Assertion validation.
- SAML request validation.
- SAML response validation.
- Signed assertions.
- Signed messages.
- Encryption where supported.
- Certificate management.
- Certificate rotation.
- NameID mapping.
- Attribute mapping.
- SSO.
- Single Logout where supported.
- External SAML federation.
- SAML-to-OIDC integration.

Implementation must use a compatible open-source SAML library, with its license and security maintenance reviewed before adoption.

### 5.14 Key and cryptographic management module

This is a critical security module.

**Key types**
- Signing keys.
- Encryption keys.
- External provider credentials.
- Application credentials.
- Client secrets.
- Data protection keys.
- Webhook or integration secrets.

**Key lifecycle**

| State | Description |
|---|---|
| Generated | Key created but not active |
| Active | Used for signing or encryption |
| Retiring | No longer used for new issuance, but retained for validation/decryption |
| Retired | No longer accepted for normal operations |
| Revoked | Explicitly invalidated |
| Destroyed | Securely destroyed according to retention policy |

**Features**
- Generate signing keys.
- Generate encryption keys.
- Store private keys securely.
- Publish public signing keys through JWKS.
- Configure key algorithms.
- Configure key activation dates.
- Configure key expiration dates.
- Automated rotation.
- Manual rotation.
- Key versioning.
- Emergency key revocation.
- Key recovery procedures.
- Key usage audit.
- Per-realm key isolation.
- Key backup and recovery.

**Recommended implementation**
- OpenBao for secret storage.
- ASP.NET Core integration for retrieving credentials.
- OpenIddict for protocol-level signing and encryption.
- Custom key lifecycle orchestration.

OpenBao is not a replacement for the application's key lifecycle logic. Synvro must implement rotation, activation, overlap, retention, revocation and recovery.

### 5.15 Consent management module

Features:
- First-party application consent.
- Third-party application consent.
- Required consent.
- Explicit consent.
- Remembered consent.
- Consent expiration.
- Consent revocation.
- Scope-level consent.
- User consent history.
- Administrative consent review.
- Application consent reporting.

The platform must distinguish between an application's requested permissions and the permissions actually authorized by the user.

### 5.16 User provisioning module — SCIM 2.0

The system must support automated enterprise identity provisioning.

**SCIM resources:** Users; Groups; Enterprise user attributes.

**Endpoints**

```
/scim/v2/Users
/scim/v2/Users/{id}
/scim/v2/Groups
/scim/v2/Groups/{id}
/scim/v2/ServiceProviderConfig
/scim/v2/ResourceTypes
/scim/v2/Schemas
```

**Features**
- Create user.
- Update user.
- Delete/deactivate user.
- Search users.
- Filter users.
- Pagination.
- Group management.
- Group membership synchronization.
- Bulk operations.
- Attribute mapping.
- External identifier mapping.
- Provisioning audit.
- Duplicate provisioning protection.
- Idempotent operations.

The system must implement applicable SCIM 2.0 specifications and interoperability tests.

### 5.17 Audit and security monitoring module

**Audit events**
- Login success.
- Login failure.
- Logout.
- Password change.
- Password reset.
- MFA enrollment.
- MFA removal.
- Passkey registration.
- Passkey removal.
- User creation.
- User suspension.
- User deletion.
- Role changes.
- Permission changes.
- Application creation.
- Client secret rotation.
- Token revocation.
- Key rotation.
- Realm configuration changes.
- Federation configuration changes.
- Administrative actions.

**Audit features**
- Search audit records.
- Filter by user.
- Filter by realm.
- Filter by application.
- Filter by event.
- Filter by time.
- Export audit records.
- Record actor and target.
- Record correlation ID.
- Record event outcome.
- Record timestamp.
- Protect audit records against unauthorized modification.
- Configure retention policies.

Audit records must never contain plaintext passwords, client secrets, private keys, full access tokens or recovery codes.

**Security monitoring**
- Failed-login monitoring.
- Brute-force detection.
- Credential stuffing detection.
- Suspicious login detection.
- Abnormal token activity.
- Repeated OTP failures.
- Suspicious account recovery.
- Key misuse alerts.
- Unusual administrative actions.
- Security notifications.

### 5.18 Notification management module

Features:
- Email provider configuration.
- SMTP configuration.
- Email templates.
- SMS provider configuration.
- Notification templates.
- Email verification.
- Password reset notifications.
- Login alerts.
- MFA alerts.
- Account suspension notifications.
- Security alerts.
- Notification history.
- Retry mechanism.
- Delivery status.
- Template localization.

The system should support SMTP without requiring a paid email service. Delivery-provider costs are operational expenses.

### 5.19 Branding and login experience module

Each realm must be able to customize its authentication experience.

Features:
- Realm logo.
- Favicon.
- Login page branding.
- Registration page branding.
- Password reset branding.
- Email templates.
- Primary color.
- Secondary color.
- Typography.
- Background image.
- Custom terms and privacy links.
- Supported languages.
- Custom login messages.

Security requirements:
- No arbitrary tenant-provided JavaScript.
- Strict Content Security Policy.
- Safe HTML sanitization.
- Controlled template customization.
- No cross-realm asset access.

### 5.20 API and integration management module

Features:
- REST API.
- OpenAPI documentation.
- API versioning.
- API authentication.
- API authorization.
- Rate limiting.
- Pagination.
- Filtering.
- Sorting.
- Correlation IDs.
- Idempotency for suitable operations.
- Webhooks.
- Webhook signing.
- Webhook retry.
- Integration credentials.
- API usage monitoring.

Webhooks should support events such as: User created; User updated; User disabled; Realm created; Application created; Role assigned; Session revoked; Security incident detected.

### 5.21 Reporting and analytics module

The platform must provide dashboards and reports for:
- Total realms.
- Total users.
- Active users.
- Suspended users.
- Registered applications.
- Active sessions.
- Login success rate.
- Login failure rate.
- MFA adoption.
- Passkey adoption.
- External provider usage.
- Token issuance volume.
- Token revocation volume.
- Security incidents.
- User registration trends.
- Realm-level usage.

Analytics must respect realm and administrative permissions.

---

## 6. Non-functional requirements

### 6.1 Security requirements

| ID | Requirement |
|---|---|
| SEC-001 | Enforce TLS for all production authentication traffic |
| SEC-002 | Use secure password hashing |
| SEC-003 | Never store plaintext passwords |
| SEC-004 | Use secure cookies with appropriate attributes |
| SEC-005 | Validate redirect URIs exactly |
| SEC-006 | Enforce PKCE for public clients |
| SEC-007 | Validate issuer and audience |
| SEC-008 | Protect against CSRF |
| SEC-009 | Protect against XSS |
| SEC-010 | Protect against SQL injection |
| SEC-011 | Enforce realm isolation |
| SEC-012 | Implement rate limiting |
| SEC-013 | Implement brute-force protection |
| SEC-014 | Protect signing and encryption keys |
| SEC-015 | Implement token revocation |
| SEC-016 | Protect administrative operations |
| SEC-017 | Implement security auditing |
| SEC-018 | Implement secure recovery procedures |
| SEC-019 | Protect against replay attacks where applicable |
| SEC-020 | Support security incident response |

### 6.2 Performance

Initial targets, to be validated through load testing:
- Normal authentication requests: p95 under 300 ms excluding external network dependencies.
- Token validation: p95 under 50 ms for local validation under the reference environment.
- Administrative list queries: p95 under 500 ms for normal paginated requests.
- Support horizontal scaling of stateless API instances.
- Support database connection pooling.
- Support Redis caching where appropriate.
- Avoid unnecessary database calls during token validation.

These are targets, not guaranteed performance figures.

### 6.3 Availability
- Health checks.
- Readiness checks.
- Liveness checks.
- Graceful shutdown.
- Database backup.
- Recovery procedures.
- Monitoring.
- Alerting.
- High-availability deployment support.
- Key backup and recovery.

### 6.4 Scalability

The system must support:
- Multiple backend instances.
- Multiple authentication server instances.
- Multiple API instances.
- Shared PostgreSQL infrastructure.
- Shared distributed cache.
- Centralized key management.
- Independent realm scaling where operationally justified.

### 6.5 Maintainability
- Modular code organization.
- Automated testing.
- Database migrations.
- API documentation.
- Structured logging.
- Dependency license inventory.
- Security dependency scanning.
- Automated CI/CD.
- Versioned configuration.
- Architecture decision records.

---

## 7. System architecture requirements

### 7.1 Architectural style

The initial implementation must use a modular monolith.

Microservices are not required for the initial release.

The architecture must support future extraction of independently deployable services without redesigning the entire domain model.

### 7.2 Logical architecture

```
Presentation Layer
  React Identity Console · Login UI · Account Portal
        ↓
Application Layer
  Use Cases · Commands · Queries · Authorization
        ↓
Domain Modules
  Platform & Realm | Users & Organizations | Authentication | Authorization
  Applications | Protocols | Tokens & Keys | Federation | Sessions | Consent
  Provisioning | Audit & Security
        ↓
Infrastructure Layer
  PostgreSQL · Redis/Valkey · OpenBao · Email · SMS
```

### 7.3 Application boundaries

The system must maintain clear boundaries between:
1. Custom identity domain.
2. OpenIddict protocol infrastructure.
3. User authorization policies.
4. Realm management.
5. Key management.
6. External integrations.

OpenIddict entities must not become the primary user or organization domain model.

### 7.4 Deployment architecture

The platform must support:
- Single VPS deployment.
- Docker Compose deployment.
- Dokploy deployment.
- Linux deployment.
- Reverse proxy deployment.
- Multiple application instances.
- Separate PostgreSQL deployment.
- Separate Redis/Valkey deployment.
- External OpenBao deployment.

Kubernetes support may be added later, but must not be required.

---

## 8. Frontend requirements

The platform must contain three user-facing experiences.

### 8.1 Identity Console

For platform, realm and organization administrators.

Main navigation:

```
Dashboard
├── Platform:    General Settings · Administrators · System Health · Security Settings
├── Realms:      Realm List · Realm Details · Users · Organizations · Groups · Applications
│                Roles · Permissions · Scopes · Identity Providers · Branding
├── Security:    Authentication Policies · MFA Policies · Passkeys · Sessions
│                Signing Keys · Encryption Keys · Security Events
├── Federation:  OIDC Providers · SAML Providers · Account Linking
├── Provisioning: SCIM · Provisioning Logs
├── Audit:       Login History · Administrative Activity · Security Audit
└── System:      Email · SMS · Integrations · Maintenance
```

Menus and data must be filtered according to the administrator's realm and permissions.

### 8.2 Authentication Portal

This portal provides:
- Login.
- Registration.
- Forgot password.
- Reset password.
- Email verification.
- MFA challenge.
- Passkey login.
- External provider login.
- Consent screen.
- Logout.
- Account recovery.

### 8.3 Account Portal

End users must be able to:
- View profile.
- Update profile.
- Change password.
- Manage MFA.
- Register passkeys.
- View connected applications.
- Review granted consents.
- Revoke application consent.
- View active sessions.
- Revoke sessions.
- View login history.
- Manage external linked accounts.
- Download or request their personal data.
- Request account deletion.

---

## 9. Data management requirements

### 9.1 Main domain entities

| Module | Primary entities |
|---|---|
| Platform | PlatformSettings, PlatformAdministrator |
| Realm | Realm, RealmDomain, RealmSettings |
| Users | User, UserProfile, UserCredential, UserEmail, UserPhone |
| Organization | Organization, OrganizationMember |
| Groups | Group, GroupMember |
| Authentication | AuthenticationMethod, UserAuthenticator, RecoveryCode |
| Applications | Application, ApplicationCredential, RedirectUri |
| Authorization | Role, Permission, RolePermission, UserRole |
| Policies | Policy, PolicyVersion, PolicyCondition |
| Protocol | OpenIddict Application, Authorization, Scope, Token |
| Sessions | UserSession, DeviceRegistration |
| Federation | IdentityProvider, ExternalAccount |
| Keys | SigningKey, EncryptionKey, KeyVersion |
| Consent | UserConsent, ConsentScope |
| Provisioning | ScimResource, ProvisioningEvent |
| Audit | AuditEvent, SecurityEvent |
| Notification | NotificationTemplate, NotificationDelivery |

These are logical domain entities. Actual OpenIddict persistence entities must follow the supported OpenIddict store model.

### 9.2 Data isolation
- Every tenant-owned record must have an explicit realm ownership boundary.
- Organization-owned data must include an organization boundary where applicable.
- Administrative access must be authorized before accessing tenant records.
- Background jobs must carry the appropriate tenant context.
- Cross-realm queries must be prohibited by default.
- Data exports must respect authorization.
- Audit records must identify the originating realm.

### 9.3 Data retention

Administrators must be able to configure retention policies for:
- Authentication history.
- Audit history.
- Security events.
- Revoked tokens.
- Expired tokens.
- User sessions.
- Deleted user records.
- Provisioning events.
- Notification history.

Legal and contractual retention obligations must take precedence over generic deletion schedules.

---

## 10. Business workflows

### 10.1 Realm creation
1. Platform administrator opens the Identity Console.
2. Administrator selects Create Realm.
3. Enters realm name and unique slug.
4. Configures the authentication hostname.
5. Selects default security policies.
6. Configures realm branding.
7. System validates the hostname and slug.
8. System provisions the realm.
9. System initializes realm-specific configuration and keys.
10. Realm becomes available after successful provisioning.

### 10.2 Application registration
1. Realm administrator opens Applications.
2. Selects Create Application.
3. Chooses application type.
4. Enters application name.
5. Defines redirect URIs.
6. Defines allowed logout URIs.
7. Selects allowed grant types.
8. Assigns scopes and resources.
9. Configures client authentication.
10. System creates client registration.
11. Administrator receives the client ID and, where applicable, initial client secret.

### 10.3 User registration
1. User opens the realm login portal.
2. Selects Register.
3. Enters required information.
4. System validates registration rules.
5. System sends verification email.
6. User verifies email.
7. System activates or submits the account for approval according to realm policy.
8. User can authenticate when eligible.

### 10.4 Passkey registration
1. User authenticates.
2. Opens account security settings.
3. Selects Add Passkey.
4. Server creates a WebAuthn challenge.
5. Browser invokes the device authenticator.
6. Authenticator creates a credential.
7. Server verifies the registration response.
8. Public credential information is stored.
9. User receives confirmation.

### 10.5 Key rotation
1. Rotation policy identifies a key approaching its rotation threshold.
2. Key-management service generates a new key.
3. New key is securely stored.
4. New public key is published.
5. New key becomes active.
6. Old signing key remains available for validating tokens already issued.
7. Old key is retired according to token lifetime and operational policy.
8. Rotation event is audited.

Emergency revocation must have a separate procedure, because simply waiting for normal token expiry may be unsafe after a key compromise.

---

## 11. Business rules

| ID | Business rule |
|---|---|
| BR-001 | Every customer user belongs to a realm |
| BR-002 | Realm slug must be unique |
| BR-003 | Reserved slugs cannot be registered |
| BR-004 | User authentication must resolve the realm first |
| BR-005 | Unknown realms must not fall back to a default customer realm |
| BR-006 | Users cannot access other realms without explicit authorization |
| BR-007 | Client applications must have unique client IDs within the relevant identity installation |
| BR-008 | Public clients must use PKCE |
| BR-009 | Redirect URIs must be explicitly registered |
| BR-010 | Client secrets must never be exposed again in plaintext after initial issuance |
| BR-011 | Disabled applications cannot obtain new tokens |
| BR-012 | Suspended users cannot authenticate |
| BR-013 | Revoked sessions cannot be restored without a new authentication process |
| BR-014 | Every privileged administrative operation must be audited |
| BR-015 | MFA enforcement must follow applicable realm and application policies |
| BR-016 | Token audience must match the intended resource server |
| BR-017 | Access tokens must not be treated as proof of an active user session |
| BR-018 | Private signing keys must never be returned by APIs |
| BR-019 | Tenant administrators cannot modify platform-level settings |
| BR-020 | Realm deletion must follow a controlled lifecycle |
| BR-021 | Deleted realm slugs must be reserved for a configurable period |
| BR-022 | Consent revocation must affect subsequent authorization decisions |
| BR-023 | External identity linking must require verified ownership |
| BR-024 | User and group provisioning must be idempotent where applicable |
| BR-025 | Audit records must not expose credentials or secrets |

---

## 12. Reporting requirements

The system must include downloadable reports.

| Report | Available filters |
|---|---|
| User Report | Realm, status, organization |
| Application Report | Realm, type, status |
| Login Report | User, date, outcome |
| MFA Report | Realm, MFA method |
| Session Report | User, application, device |
| Token Report | Application, status, date |
| Security Report | Event type, severity, date |
| Audit Report | Actor, target, operation |
| Federation Report | Provider, realm, status |
| Provisioning Report | Provider, resource, outcome |
| Key Management Report | Key type, state, realm |

Supported export formats: CSV, JSON, PDF.

---

## 13. Testing and acceptance criteria

The platform must pass the following acceptance tests before production release.

| ID | Acceptance criterion |
|---|---|
| AC-001 | Administrator can create and manage realms |
| AC-002 | Realm isolation prevents unauthorized cross-realm access |
| AC-003 | Unknown realm hostname returns an appropriate error |
| AC-004 | OIDC discovery metadata is available |
| AC-005 | Authorization Code + PKCE works with a test SPA |
| AC-006 | Confidential web application authentication works |
| AC-007 | Client Credentials works for authorized service applications |
| AC-008 | Refresh token rotation and reuse detection work |
| AC-009 | API validates access token signature, issuer and audience |
| AC-010 | User registration and verification work |
| AC-011 | Password recovery works securely |
| AC-012 | MFA enrollment and authentication work |
| AC-013 | Passkey registration and authentication work |
| AC-014 | RBAC prevents unauthorized operations |
| AC-015 | ABAC evaluates resource attributes correctly |
| AC-016 | Session revocation works |
| AC-017 | External OIDC federation works |
| AC-018 | Key rotation works without unnecessary authentication failures |
| AC-019 | Revoked credentials cannot be used to obtain new authorization |
| AC-020 | Administrative operations are audited |
| AC-021 | SCIM user provisioning works |
| AC-022 | SAML federation works in the enterprise release |
| AC-023 | Backup and recovery are successfully tested |
| AC-024 | Multiple backend instances operate correctly |
| AC-025 | No mandatory commercial component is required |

### 13.1 Security acceptance

Additionally, production approval requires:
- Threat modeling.
- OWASP ASVS-based security review.
- OAuth/OIDC security testing.
- Cross-tenant penetration testing.
- Dependency vulnerability scanning.
- Secret scanning.
- Cryptographic key recovery testing.
- Session and cookie security testing.
- Rate-limit and brute-force testing.
- Disaster recovery testing.

---

## 14. Release scope

I recommend three major releases rather than trying to develop everything at once.

| Capability | Release 1 | Release 2 | Release 3 |
|---|---|---|---|
| Multi-realm | Yes | | |
| User management | Yes | | |
| OAuth/OIDC | Yes | | |
| Application management | Yes | | |
| RBAC | Yes | | |
| Basic ABAC | Yes | | |
| MFA/TOTP | Yes | | |
| Key lifecycle | Yes | | |
| Sessions and audit | Yes | | |
| OIDC federation | Yes | | |
| Passkeys | | Yes | |
| Advanced ABAC | | Yes | |
| SCIM 2.0 | | Yes | |
| Advanced security monitoring | | Yes | |
| SAML 2.0 | | | Yes |
| Advanced enterprise federation | | | Yes |
| Advanced risk-based authentication | | | Yes |

---

## 15. Out of scope

The initial product is not intended to provide:
- A complete HR management system.
- An ERP user administration replacement.
- An external SIEM platform.
- A commercial managed identity cloud service.
- A hardware HSM implementation.
- A proprietary identity analytics service.
- A mandatory Kubernetes deployment.
- A mandatory commercial IAM integration.

These may be integrated through future extensions.

---

## 16. Technical constraints and implementation decisions

The following decisions should be treated as architecture constraints during development.

| Decision | Approved direction |
|---|---|
| Backend framework | .NET 10 LTS |
| Frontend | React + TypeScript |
| Identity protocol | OpenIddict |
| Architecture | Modular Monolith |
| Database | PostgreSQL |
| Data access | EF Core for writes and persistence; Dapper where useful for queries |
| Cache | Valkey |
| Secret storage | OpenBao |
| Authorization | Custom RBAC/ABAC |
| Passkeys | Open-source WebAuthn |
| SAML | Open-source implementation |
| SCIM | Custom SCIM 2.0 module |
| Deployment | Docker Compose |
| API style | REST + OpenAPI |
| Authentication | OAuth 2.0 + OIDC |
| Source control | GitHub or self-hosted GitLab |
| CI/CD | Open-source pipeline tooling |

.NET 10 is preferred over .NET 8 because this project is being specified in November 2026 and should target a supported LTS release.

---

## 17. Project deliverables

The development team must deliver:
1. Complete backend source code.
2. Complete React frontend source code.
3. Database schema and migrations.
4. OpenIddict configuration.
5. Authentication and authorization modules.
6. Realm management module.
7. API documentation.
8. Database deployment scripts.
9. Docker Compose deployment configuration.
10. CI/CD configuration.
11. Unit tests.
12. Integration tests.
13. Security testing documentation.
14. Backup and recovery documentation.
15. Administrator documentation.
16. Developer documentation.
17. Deployment and maintenance documentation.
18. Dependency and license inventory.
19. Architecture diagrams.
20. ADR records for major technical decisions.

---

## 18. Final approval criteria

Synvro Identity will be considered ready for its first production release when:
- All P0 requirements are implemented.
- OIDC interoperability tests pass.
- Multi-realm isolation is independently verified.
- Security acceptance tests pass.
- Key rotation and recovery are verified.
- Database backup and restore are tested.
- Deployment works without commercial software dependencies.
- All source code and build instructions are delivered.
- All third-party dependencies have approved licenses.

---

## Final architectural recommendation (from the BRS author)

Three important boundaries must be maintained:

**Boundary 1 — OpenIddict = Protocol engine.** OAuth 2.0, OIDC, authorization endpoints, token issuance, protocol-level client and scope management, and token validation.

**Boundary 2 — Synvro = IAM business platform.** Users, realms, organizations, RBAC, ABAC, MFA, passkeys, sessions, applications administration, federation, audit and security.

**Boundary 3 — Open-source infrastructure = Operational foundation.** PostgreSQL, Valkey, OpenBao, Prometheus, OpenTelemetry and Docker.

One important scope decision: the BRS describes the complete target product. Release 1 should not attempt to deliver every advanced enterprise feature simultaneously. Implement the P0 scope first, validate security and interoperability, and then expand.

This gives ownership of the complete platform without relying on RSK AdminUI, Key Rotation, Enforcer, Passkeys, SCIM or SAML commercial licenses.

The BRS above should be treated as the proposed baseline, ready for requirements review and conversion into a Software Requirements Specification (SRS), module-wise technical designs and implementation tasks.
