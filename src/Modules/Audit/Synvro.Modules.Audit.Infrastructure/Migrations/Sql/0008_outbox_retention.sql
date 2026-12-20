-- Module 015, FR-FND-010 (AS-FND-18): finished outbox rows are deleted after their retention period, by the retention identity only. Forward-only (expand). Lives here because an audit
-- record may only go once it is in the audit store: records written before the store existed have no other copy. Legal hold is module 001's restriction (its migration 0011).

CREATE FUNCTION audit.has_record(record uuid, at timestamptz) RETURNS boolean
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
  SELECT EXISTS (SELECT 1 FROM audit.audit_events e WHERE e.id = record AND e.occurred_at = at)
$$;
REVOKE ALL ON FUNCTION audit.has_record(uuid, timestamptz) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION audit.has_record(uuid, timestamptz) TO synvro_retention;

CREATE POLICY retention_read ON core.outbox_messages FOR SELECT TO synvro_retention USING (true);
CREATE POLICY retention_delete ON core.outbox_messages FOR DELETE TO synvro_retention
  USING (state IN ('Dispatched', 'Discarded') AND created_at < now() - interval '1 day'
    AND (type NOT IN ('audit.recorded', 'audit.platform_scope_entered') OR audit.has_record(id, created_at)));
-- Not the payload: deleting a row needs none of it.
REVOKE SELECT ON core.outbox_messages FROM synvro_retention;
GRANT SELECT (id, organization_id, type, state, created_at) ON core.outbox_messages TO synvro_retention;
CREATE INDEX ix_outbox_finished ON core.outbox_messages (created_at) WHERE state IN ('Dispatched', 'Discarded');
