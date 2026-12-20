-- Module 001, FR-FND-010: the retention identity asks whether an organization is under legal hold without being able to read the organizations. Forward-only (expand).

CREATE FUNCTION organizations.under_legal_hold(organization uuid) RETURNS boolean
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
  SELECT EXISTS (SELECT 1 FROM organizations.organizations o WHERE o.id = organization AND o.legal_hold_reason IS NOT NULL)
$$;
REVOKE ALL ON FUNCTION organizations.under_legal_hold(uuid) FROM PUBLIC;
GRANT USAGE ON SCHEMA organizations TO synvro_retention;
GRANT EXECUTE ON FUNCTION organizations.under_legal_hold(uuid) TO synvro_retention;

-- Whatever else allows the retention identity to delete an outbox row, nothing of an organization under legal hold goes.
CREATE POLICY legal_hold ON core.outbox_messages AS RESTRICTIVE FOR DELETE TO synvro_retention
  USING (organization_id IS NULL OR NOT organizations.under_legal_hold(organization_id));
