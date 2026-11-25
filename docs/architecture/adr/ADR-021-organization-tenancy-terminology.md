# ADR-021: Organization terminology (Casdoor-style tenant model)

- **Status:** Accepted (2026-11-21, owner instruction: follow Casdoor's concepts, not Keycloak's realm model)
- **Date:** 2026-11-21
- **Deciders:** project owner
- **Requirement:** BRS-v1.1 A-17; ADR-002 (design unchanged)

## Context
The spec pack used Keycloak's word "realm" for the isolated identity environment, and "organization" for an optional sub-boundary inside a realm. The owner wants Casdoor's model: the **Organization** is the tenant, and users, applications, providers, roles and policies belong to one organization. Module 001 (the first module to use the term in a database or API) had not started, so the change was cheap.

## Decision
| Before | After |
|---|---|
| Realm (tenant) | **Organization** |
| Organization (sub-boundary inside a realm, spec 005) | **Unit** |
| `realm_id`, `app.realm_id`, `IRealmContext`, `RealmId`, `Synvro.BuildingBlocks.Realms` | `organization_id`, `app.organization_id`, `IOrganizationContext`, `OrganizationId`, `Synvro.BuildingBlocks.Organizations` |
| `/admin/v1/realms/{realmId}/…` | `/admin/v1/organizations/{organizationId}/…` |
| `org.*` permissions, `org-admin`, `orgs` schema | `unit.*`, `unit-admin`, `units` schema |
| Spec folders `001-realm-tenancy`, `005-organizations-groups` | `001-organization-tenancy`, `005-units-groups` |

- **Isolation design is unchanged** (ADR-002): per-transaction `set_config`, `NULLIF` policy, non-owner `synvro_app`, `PlatformScope`. Only names changed.
- **IDs stay stable.** `FR-RLM-*`, `FR-ORG-*`, `AS-*`, `AB-*` and all trace ids keep their prefixes so traceability, test traits and the check scripts keep working. `RLM` reads as "organization (tenant)" and `ORG` as "Unit".
- **Frozen baseline.** `BRS-v1.0-original.md` is not edited; it still says "realm" and "organization". BRS-v1.1 A-17 is the translation table.
- **Platform administrator** and the platform break-glass rules (D4) are unchanged. The "platform organization" is the organization that authenticates platform administrators.
- Tooling: `scripts/rename-realm-to-organization.sh` performed the migration (kept for review).

## Consequences
Casdoor users find familiar words. Historical text (ADR-002, ADR-003 file names, spike results) was renamed in place; this ADR is the record of the change. The OpenAPI contracts are still `1.0.0-draft`, so the renamed paths are not a breaking change for any consumer.
