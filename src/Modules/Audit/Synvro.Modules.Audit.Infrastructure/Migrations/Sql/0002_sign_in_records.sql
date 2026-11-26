-- Module 015: records of sign-ins and sessions (AS-AUD-02) carry an outcome and, in their data, the authentication methods or why a sign-in failed. Forward-only. The function keeps its owner,
-- privileges and trigger; the hash (version 1) covers the same fields as before.

CREATE OR REPLACE FUNCTION audit.append_from_outbox() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE
  event audit.audit_events;
  head  audit.chain_heads;
  actor jsonb := coalesce(NEW.payload -> 'actor', '{}'::jsonb);
  target jsonb := coalesce(NEW.payload -> 'target', '{}'::jsonb);
BEGIN
  event.id := NEW.id;
  event.organization_id := NEW.organization_id;
  event.scope_key := coalesce(NEW.organization_id::text, 'platform');
  event.occurred_at := NEW.created_at;
  -- The writers spell the keys either way. A service client is an application (data model).
  event.actor_type := coalesce(actor ->> 'Type', actor ->> 'type');
  IF event.actor_type = 'client' THEN
    event.actor_type := 'application';
  END IF;
  event.actor_id := coalesce(actor ->> 'Id', actor ->> 'id')::uuid;
  event.action := CASE WHEN NEW.type = 'audit.platform_scope_entered' THEN 'platform.scope.enter' ELSE NEW.payload ->> 'action' END;
  event.target_type := coalesce(target ->> 'Type', target ->> 'type');
  event.target_id := coalesce(target ->> 'Id', target ->> 'id');
  -- A record without an outcome describes the change it commits with; sign-in records say when something was refused.
  event.outcome := coalesce(NEW.payload ->> 'outcome', 'success');
  event.correlation_id := NEW.correlation_id;
  -- An allow-list (FR-AUD-006): nothing else of the payload is kept.
  -- 'methods' are authentication method names and 'failure' a fixed code. 'reason' is kept for platform-scope entries only: elsewhere it could be text a person typed.
  event.data_jsonb := jsonb_strip_nulls(jsonb_build_object('roles', NEW.payload -> 'roles', 'methods', NEW.payload -> 'methods', 'failure', NEW.payload -> 'failure',
    'reason', CASE WHEN NEW.type = 'audit.platform_scope_entered' THEN NEW.payload -> 'reason' END));
  event.hash_version := 1;

  -- The head row is locked until the transaction ends, so appends to one chain happen one after another and it cannot fork.
  INSERT INTO audit.chain_heads (scope_key, last_seq, last_hash, updated_at)
    VALUES (event.scope_key, 0, decode(repeat('00', 32), 'hex'), now()) ON CONFLICT (scope_key) DO NOTHING;
  SELECT * INTO STRICT head FROM audit.chain_heads WHERE scope_key = event.scope_key FOR UPDATE;
  event.seq := head.last_seq + 1;
  event.prev_hash := head.last_hash;
  event.hash := audit.event_hash(event);

  INSERT INTO audit.audit_events VALUES (event.*);
  UPDATE audit.chain_heads SET last_seq = event.seq, last_hash = event.hash, updated_at = now() WHERE scope_key = event.scope_key;
  RETURN NULL;
END
$$;
