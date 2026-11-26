-- Module 015: the client's IP address (FR-AUD-001). Owner decision 2026-11-26 (spec 015 section 9): the address is kept apart from the chain, which holds a digest of it taken with a
-- random value of that record. Erasing the address and its value (ADR-018) leaves the chain verifiable, and what is left cannot be searched for by trying addresses. Forward-only.

ALTER TABLE audit.audit_events ADD COLUMN ip_digest bytea NULL CHECK (ip_digest IS NULL OR length(ip_digest) = 32);
-- The column of version 1 was never filled and must stay so: an address in it could not be erased.
ALTER TABLE audit.audit_events ADD CONSTRAINT audit_events_ip_unused CHECK (ip IS NULL);

CREATE TABLE audit.event_addresses (
  event_id        uuid        PRIMARY KEY,
  scope_key       text        NOT NULL,
  organization_id uuid        NULL,
  occurred_at     timestamptz NOT NULL,
  ip              inet        NOT NULL,
  salt            bytea       NOT NULL CHECK (length(salt) = 32)
);
CREATE INDEX ix_audit_address_time ON audit.event_addresses (organization_id, occurred_at DESC);

ALTER TABLE audit.event_addresses ENABLE ROW LEVEL SECURITY;
ALTER TABLE audit.event_addresses FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON audit.event_addresses FOR SELECT TO synvro_app
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON audit.event_addresses FOR SELECT TO synvro_platform USING (true);
CREATE POLICY owner_writes ON audit.event_addresses TO CURRENT_USER USING (true) WITH CHECK (true);
-- Erasure and, later, retention. The retention role sees and removes addresses; it cannot change one or touch the chain.
CREATE POLICY retention_read ON audit.event_addresses FOR SELECT TO synvro_retention USING (true);
CREATE POLICY retention_erase ON audit.event_addresses FOR DELETE TO synvro_retention USING (true);
GRANT SELECT ON audit.event_addresses TO synvro_app, synvro_platform;
GRANT USAGE ON SCHEMA audit TO synvro_retention;
GRANT SELECT, DELETE ON audit.event_addresses TO synvro_retention;

-- Version 1 is unchanged, so records already stored keep their hashes. Version 2 covers the digest of the address in place of the address.
CREATE OR REPLACE FUNCTION audit.event_hash(e audit.audit_events) RETURNS bytea
LANGUAGE sql STABLE SET search_path = pg_catalog AS $$
  SELECT sha256(e.prev_hash || convert_to((jsonb_build_object(
    'version', e.hash_version, 'id', e.id, 'scope', e.scope_key, 'organizationId', e.organization_id, 'seq', e.seq,
    'occurredAt', to_char(e.occurred_at AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
    'actorType', e.actor_type, 'actorId', e.actor_id, 'action', e.action, 'targetType', e.target_type, 'targetId', e.target_id,
    'outcome', e.outcome, 'correlationId', e.correlation_id, 'data', e.data_jsonb)
    || CASE WHEN e.hash_version = 1 THEN jsonb_build_object('ip', host(e.ip)) ELSE jsonb_build_object('ipDigest', encode(e.ip_digest, 'hex')) END)::text, 'UTF8'))
$$;

CREATE OR REPLACE FUNCTION audit.append_from_outbox() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE
  event audit.audit_events;
  head  audit.chain_heads;
  actor jsonb := coalesce(NEW.payload -> 'actor', '{}'::jsonb);
  target jsonb := coalesce(NEW.payload -> 'target', '{}'::jsonb);
  -- Given by the writer for this transaction only; never stored in the outbox.
  address inet := NULLIF(current_setting('app.client_ip', true), '')::inet;
  salt bytea;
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
  event.hash_version := 2;
  IF address IS NOT NULL THEN
    salt := uuid_send(gen_random_uuid()) || uuid_send(gen_random_uuid()); -- 244 random bits
    event.ip_digest := sha256(salt || convert_to(host(address), 'UTF8'));
  END IF;

  -- The head row is locked until the transaction ends, so appends to one chain happen one after another and it cannot fork.
  INSERT INTO audit.chain_heads (scope_key, last_seq, last_hash, updated_at)
    VALUES (event.scope_key, 0, decode(repeat('00', 32), 'hex'), now()) ON CONFLICT (scope_key) DO NOTHING;
  SELECT * INTO STRICT head FROM audit.chain_heads WHERE scope_key = event.scope_key FOR UPDATE;
  event.seq := head.last_seq + 1;
  event.prev_hash := head.last_hash;
  event.hash := audit.event_hash(event);

  INSERT INTO audit.audit_events VALUES (event.*);
  IF address IS NOT NULL THEN
    INSERT INTO audit.event_addresses (event_id, scope_key, organization_id, occurred_at, ip, salt)
      VALUES (event.id, event.scope_key, event.organization_id, event.occurred_at, address, salt);
  END IF;
  UPDATE audit.chain_heads SET last_seq = event.seq, last_hash = event.hash, updated_at = now() WHERE scope_key = event.scope_key;
  RETURN NULL;
END
$$;

-- Adds 'address': a kept address that is not the one its record was written with. A record whose address is gone still verifies: erasure is allowed, and cannot be told from it here.
CREATE OR REPLACE FUNCTION audit.verify_chain(p_scope text) RETURNS TABLE (broken_seq bigint, problem text)
LANGUAGE plpgsql STABLE SET search_path = pg_catalog AS $$
DECLARE
  e         audit.audit_events;
  expected  bigint := 1;
  previous  bytea := decode(repeat('00', 32), 'hex');
  head      audit.chain_heads;
BEGIN
  FOR e IN SELECT * FROM audit.audit_events WHERE scope_key = p_scope ORDER BY seq LOOP
    IF e.seq <> expected THEN
      RETURN QUERY SELECT expected, 'missing'::text;
      RETURN;
    END IF;
    IF e.prev_hash <> previous THEN
      RETURN QUERY SELECT e.seq, 'link'::text;
      RETURN;
    END IF;
    IF e.hash <> audit.event_hash(e) THEN
      RETURN QUERY SELECT e.seq, 'hash'::text;
      RETURN;
    END IF;
    IF EXISTS (SELECT 1 FROM audit.event_addresses a WHERE a.event_id = e.id AND e.ip_digest IS DISTINCT FROM sha256(a.salt || convert_to(host(a.ip), 'UTF8'))) THEN
      RETURN QUERY SELECT e.seq, 'address'::text;
      RETURN;
    END IF;
    previous := e.hash;
    expected := expected + 1;
  END LOOP;

  SELECT * INTO head FROM audit.chain_heads WHERE scope_key = p_scope;
  IF FOUND AND (head.last_seq <> expected - 1 OR head.last_hash <> previous) THEN
    RETURN QUERY SELECT expected, 'missing'::text;
  END IF;
END
$$;
