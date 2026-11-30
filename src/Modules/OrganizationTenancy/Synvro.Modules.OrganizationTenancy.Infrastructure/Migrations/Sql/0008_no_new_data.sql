-- Module 001, FR-RLM-010 (AS-RLM-36): from the start of an organization's erasure no row of it is created. Forward-only (expand). The shared tables of module 000 are here for the same reason as in 0007.

-- The rules ask this as the inserting role. It answers yes or no and shows nothing else.
GRANT EXECUTE ON FUNCTION organizations.erasure_started(uuid) TO synvro_app, synvro_platform;

-- The audit trail is kept and still written to; completion publishes organization.deleted while the organization is still under erasure.
CREATE POLICY no_new_data ON core.outbox_messages AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (organization_id IS NULL OR type IN ('audit.recorded', 'audit.platform_scope_entered', 'organization.deleted') OR NOT organizations.erasure_started(organization_id));

CREATE POLICY no_new_data ON core.idempotency_keys AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

CREATE POLICY no_new_data ON organizations.provisioning_runs AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

CREATE POLICY no_new_data ON organizations.owner_invitations AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

CREATE POLICY no_new_data ON organizations.owner_recoveries AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));
