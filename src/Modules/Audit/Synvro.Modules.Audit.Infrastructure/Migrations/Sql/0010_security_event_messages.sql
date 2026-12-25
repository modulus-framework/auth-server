-- Module 015, FR-AUD-005: each security event is also queued in the outbox, in the same transaction, so that the Worker can tell the organization's security administrators.
-- The trigger function of 0009 runs as the owner, which row-level security on the outbox needs a policy for; it covers this one type. Forward-only (expand).
CREATE POLICY security_event_raise ON core.outbox_messages FOR INSERT TO CURRENT_USER WITH CHECK (type = 'security.event_raised');

CREATE FUNCTION audit.queue_security_event() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
BEGIN
  INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id, created_at)
    VALUES (gen_random_uuid(), NEW.organization_id, 'security.event_raised',
      jsonb_build_object('actor', jsonb_build_object('type', 'system'),
        'data', jsonb_build_object('securityEventId', NEW.id, 'type', NEW.type, 'severity', NEW.severity, 'subject', NEW.subject_ref)),
      NEW.id::text, NEW.occurred_at);
  RETURN NULL;
END
$$;
REVOKE ALL ON FUNCTION audit.queue_security_event() FROM PUBLIC;

CREATE TRIGGER security_event_message AFTER INSERT ON audit.security_events
  FOR EACH ROW EXECUTE FUNCTION audit.queue_security_event();
