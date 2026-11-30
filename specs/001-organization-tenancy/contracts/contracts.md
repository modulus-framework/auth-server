# Contracts: Organization and tenancy

> Contract-first (Constitution VII): these endpoints and events are the review surface. Detailed request/response schemas live in [`openapi.yaml`](openapi.yaml) in this folder (shared components in `docs/architecture/api/openapi-common.yaml`), diffed in CI. Errors are RFC 9457 problem details with stable codes; list endpoints use cursor pagination; creating POSTs accept `Idempotency-Key`.

## Endpoints

- POST /admin/v1/organizations — create
- GET /admin/v1/organizations — list (cursor paging, filters)
- GET|PATCH /admin/v1/organizations/{organizationId}
- POST /admin/v1/organizations/{organizationId}:suspend|:activate|:archive|:delete|:restore
- PUT /admin/v1/organizations/{organizationId}/owner-invitation · POST .../owner-invitation:resend (while no owner has accepted)
- GET|PUT /admin/v1/organizations/{organizationId}/settings
- *(FR-RLM-009)* GET|POST .../owner-recoveries · POST .../owner-recoveries/{recoveryId}:approve (platform) · GET .../owner-recovery · POST .../owner-recovery/{recoveryId}:cancel (organization owner). The invitation is a mail with a link to `/auth/accept-invitation` or `/auth/accept-owner-recovery` on the organization's host (pages, not part of the OpenAPI contract)
- *(FR-RLM-011)* GET|PUT .../legal-hold · POST .../legal-hold:release (platform; setting and releasing: platform owner)
- POST /admin/v1/organizations:validate-hostname
- POST /admin/v1/organizations/{organizationId}/config:export · POST /admin/v1/organizations:import (dry-run flag)
- GET /admin/v1/reserved-slugs · PUT (platform owner only)

## Integration events published

- `organization.created`
- `organization.provisioning_requested`
- `organization.provisioning_step_completed` (`data.step` = `keys` | `rbac-defaults`; **published by 006 and 013, declared in 001 Contracts**, consumed by the provisioning saga)
- `organization.status_changed`
- `organization.settings_changed`
- `organization.owner_invitation_requested` (organization id only; consumed by 004)
- `organization.owner_recovery_requested` (organization id, recovery id, ids of the owners at that moment; consumed by 004, which mails them)
- `organization.owner_recovery_invited` (organization id, recovery id, ids of the owners at the time of the request; consumed by 004, which mails them and then the claimant)
- `organization.deleted (tombstone)`; **no module consumes it yet** (gap G-36)

Event envelope (all events): `{ id, type, occurredAt, organizationId, correlationId, actor, data }`; `data` never contains secrets or PII beyond ids (Constitution IV).
