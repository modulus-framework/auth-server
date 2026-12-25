-- Module 015, FR-AUD-004 (owner decision 2026-12-25): audit records and security events are kept until an organization sets a period of at least 365 days, and nothing goes under the
-- platform's legal hold on the organization or the organization's own. Records leave a chain only from its start, through one function; the chain then begins after what was recorded as
-- removed, and verifies from there. Forward-only (expand).

-- Its own schema: the role that erases it gets no way into the audit trail's schema.
CREATE SCHEMA IF NOT EXISTS audit_retention;
GRANT USAGE ON SCHEMA audit_retention TO synvro_app, synvro_platform, synvro_retention, synvro_eraser;

CREATE TABLE audit_retention.policies (
  organization_id   uuid        PRIMARY KEY,
  audit_days        integer     NULL CHECK (audit_days BETWEEN 365 AND 36500),
  security_days     integer     NULL CHECK (security_days BETWEEN 365 AND 36500),
  legal_hold        boolean     NOT NULL DEFAULT false,
  legal_hold_reason text        NULL CHECK (length(btrim(legal_hold_reason)) BETWEEN 1 AND 500),
  row_version       integer     NOT NULL DEFAULT 1,
  updated_at        timestamptz NOT NULL,
  CHECK (legal_hold = (legal_hold_reason IS NOT NULL))
);
ALTER TABLE audit_retention.policies ENABLE ROW LEVEL SECURITY;
ALTER TABLE audit_retention.policies FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON audit_retention.policies TO synvro_app
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY no_new_data ON audit_retention.policies AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));
CREATE POLICY owner_reads ON audit_retention.policies TO CURRENT_USER USING (true) WITH CHECK (true);
CREATE POLICY job_reads ON audit_retention.policies FOR SELECT TO synvro_retention USING (true);
GRANT SELECT, INSERT, UPDATE ON audit_retention.policies TO synvro_app;
GRANT SELECT (organization_id) ON audit_retention.policies TO synvro_retention;
CREATE POLICY erasing ON audit_retention.policies TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id), DELETE ON audit_retention.policies TO synvro_eraser;

CREATE FUNCTION audit.on_hold(organization uuid) RETURNS boolean
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
  SELECT organizations.under_legal_hold(organization)
      OR EXISTS (SELECT 1 FROM audit_retention.policies p WHERE p.organization_id = organization AND p.legal_hold)
$$;
REVOKE ALL ON FUNCTION audit.on_hold(uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION audit.on_hold(uuid) TO synvro_retention;

-- Client addresses past their period stay too while either hold is set.
CREATE POLICY legal_hold ON audit.event_addresses AS RESTRICTIVE FOR DELETE TO synvro_retention
  USING (organization_id IS NULL OR NOT audit.on_hold(organization_id));

-- Where each pruned chain now begins. Only audit.apply_retention writes it.
CREATE TABLE audit.chain_starts (
  scope_key   text        PRIMARY KEY,
  pruned_seq  bigint      NOT NULL CHECK (pruned_seq > 0),
  pruned_hash bytea       NOT NULL CHECK (length(pruned_hash) = 32),
  pruned_at   timestamptz NOT NULL
);
ALTER TABLE audit.chain_starts ENABLE ROW LEVEL SECURITY;
ALTER TABLE audit.chain_starts FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON audit.chain_starts FOR SELECT TO synvro_app
  USING (scope_key = NULLIF(current_setting('app.organization_id', true), ''));
CREATE POLICY platform_scope ON audit.chain_starts FOR SELECT TO synvro_platform USING (true);
CREATE POLICY owner_writes ON audit.chain_starts TO CURRENT_USER USING (true) WITH CHECK (true);
GRANT SELECT ON audit.chain_starts TO synvro_app, synvro_platform;

-- As before, but a pruned chain begins after its last removed record.
CREATE OR REPLACE FUNCTION audit.verify_span(p_scope text, p_first bigint, p_last bigint) RETURNS TABLE (checked bigint, broken_seq bigint, problem text, broken_id uuid)
LANGUAGE plpgsql STABLE SET search_path = pg_catalog AS $$
DECLARE
  e         audit.audit_events;
  expected  bigint := greatest(p_first, 1);
  previous  bytea := decode(repeat('00', 32), 'hex');
  start     audit.chain_starts;
  head      audit.chain_heads;
  has_head  boolean;
BEGIN
  checked := 0;
  SELECT * INTO start FROM audit.chain_starts s WHERE s.scope_key = p_scope;
  IF FOUND AND expected <= start.pruned_seq + 1 THEN
    expected := start.pruned_seq + 1;
    previous := start.pruned_hash;
  ELSIF expected > 1 THEN
    SELECT a.hash INTO previous FROM audit.audit_events a WHERE a.scope_key = p_scope AND a.seq = expected - 1;
    IF NOT FOUND THEN
      broken_seq := expected - 1; problem := 'missing';
      RETURN NEXT;
      RETURN;
    END IF;
  END IF;

  FOR e IN SELECT * FROM audit.audit_events a WHERE a.scope_key = p_scope AND a.seq >= expected AND (p_last IS NULL OR a.seq <= p_last) ORDER BY a.seq LOOP
    IF e.seq <> expected THEN
      broken_seq := expected; problem := 'missing';
    ELSIF e.prev_hash <> previous THEN
      broken_seq := e.seq; problem := 'link'; broken_id := e.id;
    ELSIF e.hash <> audit.event_hash(e) THEN
      broken_seq := e.seq; problem := 'hash'; broken_id := e.id;
    ELSIF EXISTS (SELECT 1 FROM audit.event_addresses a WHERE a.event_id = e.id AND e.ip_digest IS DISTINCT FROM sha256(a.salt || convert_to(host(a.ip), 'UTF8'))) THEN
      broken_seq := e.seq; problem := 'address'; broken_id := e.id;
    END IF;
    IF problem IS NOT NULL THEN
      RETURN NEXT;
      RETURN;
    END IF;
    checked := checked + 1;
    previous := e.hash;
    expected := expected + 1;
  END LOOP;

  IF p_last IS NOT NULL THEN
    IF expected <= p_last THEN
      broken_seq := expected; problem := 'missing';
    END IF;
  ELSE
    SELECT * INTO head FROM audit.chain_heads h WHERE h.scope_key = p_scope;
    has_head := FOUND;
    -- Without a head there can be no record: removing the head must not hide what was removed with it.
    IF (has_head AND (head.last_seq <> expected - 1 OR head.last_hash <> previous)) OR (NOT has_head AND expected > 1) THEN
      broken_seq := expected; problem := 'missing';
    END IF;
  END IF;
  RETURN NEXT;
END
$$;

-- The record of a run that removed something goes into the organization's own trail.
CREATE POLICY retention_record ON core.outbox_messages FOR INSERT TO CURRENT_USER
  WITH CHECK (type = 'audit.recorded' AND payload ->> 'action' = 'audit.retention.apply');

-- One batch of one organization, by the organization's own policy: the caller names no time and no record. A chain that does not verify keeps everything ('broken').
CREATE FUNCTION audit.apply_retention(p_organization uuid, p_batch integer) RETURNS TABLE (removed_events bigint, removed_security bigint, broken boolean)
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE
  policy  audit_retention.policies;
  scope   text := p_organization::text;
  pruned  bigint;
  keep    bigint;
  last    bigint;
  hash_of bytea;
BEGIN
  removed_events := 0; removed_security := 0; broken := false;
  IF p_batch < 1 THEN
    RAISE EXCEPTION 'the batch must be positive';
  END IF;
  PERFORM pg_advisory_xact_lock(hashtextextended('audit.retention:' || scope, 0));
  -- The lock on the row makes a hold set meanwhile wait until this batch is done.
  SELECT * INTO policy FROM audit_retention.policies p WHERE p.organization_id = p_organization FOR SHARE;
  IF NOT FOUND OR audit.on_hold(p_organization) THEN
    RETURN NEXT;
    RETURN;
  END IF;

  IF policy.audit_days IS NOT NULL THEN
    pruned := coalesce((SELECT s.pruned_seq FROM audit.chain_starts s WHERE s.scope_key = scope), 0);
    -- Only from the start of the chain: the first record still within the period keeps everything after it.
    keep := coalesce(
      (SELECT min(a.seq) FROM audit.audit_events a WHERE a.scope_key = scope AND a.occurred_at >= now() - make_interval(days => policy.audit_days)),
      (SELECT h.last_seq + 1 FROM audit.chain_heads h WHERE h.scope_key = scope),
      1);
    last := least(keep - 1, pruned + p_batch);
    IF last > pruned THEN
      SELECT a.hash INTO hash_of FROM audit.audit_events a WHERE a.scope_key = scope AND a.seq = last;
      IF hash_of IS NULL OR EXISTS (SELECT 1 FROM audit.verify_span(scope, pruned + 1, last) v WHERE v.problem IS NOT NULL) THEN
        broken := true;
      ELSE
        DELETE FROM audit.event_addresses d WHERE d.event_id IN (SELECT a.id FROM audit.audit_events a WHERE a.scope_key = scope AND a.seq <= last);
        DELETE FROM audit.audit_events a WHERE a.scope_key = scope AND a.seq <= last;
        GET DIAGNOSTICS removed_events = ROW_COUNT;
        INSERT INTO audit.chain_starts AS s (scope_key, pruned_seq, pruned_hash, pruned_at) VALUES (scope, last, hash_of, now())
          ON CONFLICT (scope_key) DO UPDATE SET pruned_seq = excluded.pruned_seq, pruned_hash = excluded.pruned_hash, pruned_at = excluded.pruned_at;
      END IF;
    END IF;
  END IF;

  IF policy.security_days IS NOT NULL THEN
    DELETE FROM audit.security_events d WHERE (d.id, d.occurred_at) IN
      (SELECT s.id, s.occurred_at FROM audit.security_events s
       WHERE s.organization_id = p_organization AND s.occurred_at < now() - make_interval(days => policy.security_days) LIMIT p_batch);
    GET DIAGNOSTICS removed_security = ROW_COUNT;
  END IF;

  IF removed_events + removed_security > 0 THEN
    INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id, created_at)
      VALUES (gen_random_uuid(), p_organization, 'audit.recorded',
        jsonb_build_object('action', 'audit.retention.apply', 'actor', jsonb_build_object('type', 'system'), 'target', jsonb_build_object('type', 'organization', 'id', p_organization)),
        gen_random_uuid()::text, now());
  END IF;
  RETURN NEXT;
END
$$;
REVOKE ALL ON FUNCTION audit.apply_retention(uuid, integer) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION audit.apply_retention(uuid, integer) TO synvro_retention;
