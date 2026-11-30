-- Module 001, FR-RLM-010 (8): the platform's audit trail records every completed step with the number of items it removed, in the transaction that completes it. Forward-only (expand).
-- The database writes the record: the identity that deletes gets no right on the outbox or the audit store, and chooses nothing of what the record says. It holds a fixed action,
-- the organization's id, the step's name and the count. No client address is involved: none is set in these sessions.

-- The function runs as its owner, the role that migrates; forced row-level security applies to it too. It may add platform audit records and nothing else.
CREATE POLICY erasure_step_records ON core.outbox_messages FOR INSERT TO CURRENT_USER
  WITH CHECK (organization_id IS NULL AND type = 'audit.recorded');

CREATE FUNCTION organizations.record_erasure_step() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
BEGIN
  IF NEW.completed_at IS NULL OR (TG_OP = 'UPDATE' AND OLD.completed_at IS NOT NULL) THEN
    RETURN NULL;
  END IF;
  PERFORM set_config('app.client_ip', '', true);
  INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id, created_at)
  VALUES (gen_random_uuid(), NULL, 'audit.recorded',
    jsonb_build_object('action', 'organization.erasure.step_completed', 'actor', jsonb_build_object('type', 'system'),
      'target', jsonb_build_object('type', 'organization', 'id', NEW.organization_id), 'step', NEW.step, 'items', NEW.items),
    replace(NEW.organization_id::text, '-', ''), now());
  RETURN NULL;
END
$$;
REVOKE ALL ON FUNCTION organizations.record_erasure_step() FROM PUBLIC;
CREATE TRIGGER record_erasure_step AFTER INSERT OR UPDATE ON organizations.erasure_steps FOR EACH ROW EXECUTE FUNCTION organizations.record_erasure_step();
