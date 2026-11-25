# Architecture overview (C4)

> Baseline view for review. Detailed rules: [`modules-and-boundaries.md`](modules-and-boundaries.md), [`tenancy.md`](tenancy.md), ADRs in [`adr/`](adr/README.md).

## 1. Context

See the context diagram in [`../requirements/SRS.md`](../requirements/SRS.md#2-system-context).

## 2. Containers (single deployable + worker)

```mermaid
flowchart TB
  subgraph Proxy[Reverse proxy HAProxy / Nginx: TLS, trusted-proxy headers, limits]
  end
  subgraph Web[Synvro.Host.Web ×N stateless]
    R[Organization resolver middleware]
    AUTHP[Auth pages: server-rendered]
    PROTO[OIDC endpoints: OpenIddict]
    ADMAPI[Admin / Account / Authz APIs]
    BFF[BFF for Console and Account Portal]
    STATIC[Static SPAs: console, account]
  end
  subgraph Worker[Synvro.Host.Worker]
    OUTBOX[Outbox dispatcher]
    JOBS[Key rotation, retention, rollups, reconcile]
  end
  Proxy --> R --> AUTHP & PROTO & ADMAPI & BFF & STATIC
  Web --> PG[(PostgreSQL<br/>schema per module, RLS)]
  Web --> VK[(Valkey<br/>counters, caches, pub/sub)]
  Web --> OB[(OpenBao<br/>keys, secrets)]
  Worker --> PG & VK & OB
  Worker --> SMTP[SMTP]
  Worker --> WH[Webhook receivers]
  Web & Worker --> OTEL[OTel collector] --> PROM[Prometheus] --> GRAF[Grafana optional]
```

## 3. Module view

Twenty-one R1 modules (000–018, 020, 021; 019 and the PDF part of 020 are R1.1) grouped as in BRS §7.2; allowed dependencies are Contracts-only (see the dependency table in `modules-and-boundaries.md`).

```mermaid
flowchart LR
  subgraph Core
    RLM[001 Organization] --> KEY[006 Keys]
    RLM --> USR[004 Users]
    USR --> ORG[005 Orgs/Groups]
    ORG --> AZ[013 Authorization]
  end
  subgraph Protocol
    APP[008 Apps/Scopes] --> OID[007 OIDC]
    KEY --> OID
    AZ --> OID
    SES[011 Sessions] --> OID
    CNS[012 Consent] --> OID
    MFA[010 MFA] --> AUT[009 Auth flows]
    OID --> AUT
    AUT --> FED[014 Federation]
  end
  subgraph Platform
    AUD[015 Audit]
    NTF[003 Notifications]
    API[016 Mgmt API]
    RPT[020 Reporting]
  end
  USR --> AUT
  AZ --> API
  AUD --> RPT
```

## 4. Authorization Code + PKCE sequence

```mermaid
sequenceDiagram
  autonumber
  participant B as Browser (SPA)
  participant P as Proxy
  participant A as Auth host (organization acme)
  participant S as Sessions/Users
  participant K as Keys (OpenBao)
  B->>P: GET /connect/authorize (code_challenge S256)
  P->>A: Host acme.auth… (X-Forwarded-* only from trusted peer)
  A->>A: Resolve organization → IOrganizationContext (421 if unknown)
  A->>S: SSO session? else login page (MFA per policy)
  S-->>A: session (acr/amr)
  A-->>B: 302 redirect_uri?code=…&iss=https://acme.auth…
  B->>A: POST /connect/token (code, code_verifier)
  A->>K: sign JWT (kid per organization)
  A-->>B: access_token (10 min), id_token, refresh_token (rotating)
  B->>API: call API with access token
  API->>A: JWKS (cached) → validate iss, aud, exp, signature
```

## 5. Deployment views

- **Single VPS (R1 reference):** proxy + 2 web instances + worker + PostgreSQL + Valkey + OpenBao + OTel collector on Docker Compose.
- **HA:** ≥ 3 web instances, separate PostgreSQL (primary + replica with WAL archiving), Valkey (replica/sentinel), OpenBao raft cluster (3 nodes).
- **Dokploy:** same Compose definition, secrets via Dokploy environment, proxy managed by the platform.

Details and sizing: [`../operations/deployment.md`](../operations/deployment.md).

## 6. Key architectural decisions (index)

| Concern | ADR |
|---|---|
| Modular monolith | 001 |
| Tenancy and RLS | 002 |
| OpenIddict multi-organization | 003 (spike S1) |
| User store and hashing | 004 |
| Tokens and revocation | 005 |
| Keys on OpenBao | 006 (spike S2) |
| Frontend topology | 007 (spike S4) |
| Authorization engine | 008 |
| Valkey usage | 009 |
| Audit integrity | 010 |
| Eventing and jobs | 011 |
| API conventions | 012 |
| Observability | 013 |
| Licence gate | 014 |
| Product licence | 015 (MIT, accepted) |
| Bootstrap and config | 016 |
| SAML library | 017 (R3) |
| Privacy and retention | 018 |
