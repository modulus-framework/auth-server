-- Module 015 audit and security events: schema `audit` (first slice: the append-only, hash-chained store, ADR-010). Forward-only, runs as the migrator (owner) role.
-- The application role only reads. Records arrive through the trigger below, whose functions run as the owner, so the application cannot write, change or remove the chain.
-- Records written to the outbox before this migration are not copied.

CREATE SCHEMA IF NOT EXISTS audit;
GRANT USAGE ON SCHEMA audit TO synvro_app, synvro_platform;

CREATE TABLE audit.audit_events (
  id              uuid        NOT NULL,
  scope_key       text        NOT NULL,                       -- the chain: 'platform' or the organization id
  organization_id uuid        NULL,                           -- NULL for platform records
  seq             bigint      NOT NULL CHECK (seq > 0),
  occurred_at     timestamptz NOT NULL,
  actor_type      text        NOT NULL CHECK (actor_type IN ('user', 'platform_admin', 'application', 'system', 'break_glass', 'anonymous')),
  actor_id        uuid        NULL,
  action          text        NOT NULL CHECK (action <> ''),
  target_type     text        NULL,
  target_id       text        NULL,
  outcome         text        NOT NULL CHECK (outcome IN ('success', 'failure', 'denied')),
  correlation_id  text        NOT NULL,
  ip              inet        NULL,
  data_jsonb      jsonb       NOT NULL,
  hash_version    smallint    NOT NULL DEFAULT 1,
  prev_hash       bytea       NOT NULL CHECK (length(prev_hash) = 32),
  hash            bytea       NOT NULL CHECK (length(hash) = 32),
  PRIMARY KEY (id, occurred_at)
) PARTITION BY RANGE (occurred_at);

-- Monthly partitions for 2026 to 2035, and a default so that a record is never refused for its date. Retention (FR-AUD-004) drops partitions later.
DO $$
DECLARE
  month date := date '2026-01-01';
BEGIN
  WHILE month < date '2036-01-01' LOOP
    EXECUTE format('CREATE TABLE audit.%I PARTITION OF audit.audit_events FOR VALUES FROM (%L) TO (%L)',
      'audit_events_' || to_char(month, 'YYYY_MM'), to_char(month, 'YYYY-MM-DD') || ' 00:00:00+00', to_char(month + interval '1 month', 'YYYY-MM-DD') || ' 00:00:00+00');
    month := month + interval '1 month';
  END LOOP;
END
$$;
CREATE TABLE audit.audit_events_default PARTITION OF audit.audit_events DEFAULT;

-- A unique index on a partitioned table must contain the partition key, so (scope_key, seq) cannot be unique here: the lock on the chain head is what prevents a fork.
CREATE INDEX ix_audit_chain ON audit.audit_events (scope_key, seq);
CREATE INDEX ix_audit_time ON audit.audit_events (organization_id, occurred_at DESC);
CREATE INDEX ix_audit_actor ON audit.audit_events (organization_id, actor_id, occurred_at DESC);
CREATE INDEX ix_audit_action ON audit.audit_events (organization_id, action, occurred_at DESC);

CREATE TABLE audit.chain_heads (
  scope_key  text        PRIMARY KEY,
  last_seq   bigint      NOT NULL,
  last_hash  bytea       NOT NULL CHECK (length(last_hash) = 32),
  updated_at timestamptz NOT NULL
);

ALTER TABLE audit.audit_events ENABLE ROW LEVEL SECURITY;
ALTER TABLE audit.audit_events FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON audit.audit_events FOR SELECT TO synvro_app
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON audit.audit_events FOR SELECT TO synvro_platform USING (true);
CREATE POLICY owner_writes ON audit.audit_events TO CURRENT_USER USING (true) WITH CHECK (true);

ALTER TABLE audit.chain_heads ENABLE ROW LEVEL SECURITY;
ALTER TABLE audit.chain_heads FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON audit.chain_heads FOR SELECT TO synvro_app
  USING (scope_key = NULLIF(current_setting('app.organization_id', true), ''));
CREATE POLICY platform_scope ON audit.chain_heads FOR SELECT TO synvro_platform USING (true);
CREATE POLICY owner_writes ON audit.chain_heads TO CURRENT_USER USING (true) WITH CHECK (true);

-- Only the parent tables are granted: the partitions themselves stay closed.
GRANT SELECT ON audit.audit_events, audit.chain_heads TO synvro_app, synvro_platform;

-- Hash version 1: SHA-256 of the previous hash followed by the record's fields as jsonb text (jsonb fixes key order and spacing; the time is written in UTC whatever the session's zone).
CREATE FUNCTION audit.event_hash(e audit.audit_events) RETURNS bytea
LANGUAGE sql STABLE SET search_path = pg_catalog AS $$
  SELECT sha256(e.prev_hash || convert_to(jsonb_build_object(
    'version', e.hash_version, 'id', e.id, 'scope', e.scope_key, 'organizationId', e.organization_id, 'seq', e.seq,
    'occurredAt', to_char(e.occurred_at AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
    'actorType', e.actor_type, 'actorId', e.actor_id, 'action', e.action, 'targetType', e.target_type, 'targetId', e.target_id,
    'outcome', e.outcome, 'correlationId', e.correlation_id, 'ip', host(e.ip), 'data', e.data_jsonb)::text, 'UTF8'))
$$;

CREATE FUNCTION audit.append_from_outbox() RETURNS trigger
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
  event.outcome := 'success'; -- these records commit only with the change they describe
  event.correlation_id := NEW.correlation_id;
  -- An allow-list (FR-AUD-006): nothing else of the payload is kept.
  event.data_jsonb := jsonb_strip_nulls(jsonb_build_object('roles', NEW.payload -> 'roles', 'reason', CASE WHEN NEW.type = 'audit.platform_scope_entered' THEN NEW.payload -> 'reason' END));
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

-- Deferred to commit: the chain is locked only while the transaction commits, not while the command still works (or waits for another connection that needs the same chain).
CREATE CONSTRAINT TRIGGER audit_append AFTER INSERT ON core.outbox_messages
  DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
  WHEN (NEW.type IN ('audit.recorded', 'audit.platform_scope_entered'))
  EXECUTE FUNCTION audit.append_from_outbox();

-- The first record of a chain that does not hold: 'missing' (a gap, or the newest records are gone), 'link' (it does not follow the one before it), 'hash' (its fields changed).
-- No row means the chain holds. It runs with the caller's rights, so an organization can check its own chain only. Someone with the owner's rights can rewrite a whole chain
-- consistently; the daily off-host anchors that would reveal that are not built yet.
CREATE FUNCTION audit.verify_chain(p_scope text) RETURNS TABLE (broken_seq bigint, problem text)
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
    previous := e.hash;
    expected := expected + 1;
  END LOOP;

  SELECT * INTO head FROM audit.chain_heads WHERE scope_key = p_scope;
  IF FOUND AND (head.last_seq <> expected - 1 OR head.last_hash <> previous) THEN
    RETURN QUERY SELECT expected, 'missing'::text;
  END IF;
END
$$;

REVOKE ALL ON FUNCTION audit.append_from_outbox() FROM PUBLIC;
REVOKE ALL ON FUNCTION audit.event_hash(audit.audit_events) FROM PUBLIC;
REVOKE ALL ON FUNCTION audit.verify_chain(text) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION audit.event_hash(audit.audit_events), audit.verify_chain(text) TO synvro_app, synvro_platform;
