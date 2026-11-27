-- Module 015: checking part of a chain, and the record of the anchors exported (FR-AUD-002, ADR-010). Forward-only.

-- The one chain check. It looks at the records p_first to p_last by sequence number, or from p_first to the head when p_last is null, and always returns one row: how many records held,
-- and for the first that does not, its number, the problem and its id (null when the record is gone). STABLE, so records and head are read in the caller's one snapshot.
CREATE FUNCTION audit.verify_span(p_scope text, p_first bigint, p_last bigint) RETURNS TABLE (checked bigint, broken_seq bigint, problem text, broken_id uuid)
LANGUAGE plpgsql STABLE SET search_path = pg_catalog AS $$
DECLARE
  e         audit.audit_events;
  expected  bigint := greatest(p_first, 1);
  previous  bytea := decode(repeat('00', 32), 'hex');
  head      audit.chain_heads;
  has_head  boolean;
BEGIN
  checked := 0;
  IF expected > 1 THEN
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

CREATE OR REPLACE FUNCTION audit.verify_chain(p_scope text) RETURNS TABLE (broken_seq bigint, problem text)
LANGUAGE sql STABLE SET search_path = pg_catalog AS $$
  SELECT s.broken_seq, s.problem FROM audit.verify_span(p_scope, 1, NULL) s WHERE s.problem IS NOT NULL
$$;

REVOKE ALL ON FUNCTION audit.verify_span(text, bigint, bigint) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION audit.verify_span(text, bigint, bigint) TO synvro_app, synvro_platform;

-- Which anchors were exported. The copies outside the database are what is compared; a row here only shows that one of them has since been removed.
CREATE TABLE audit.anchors (
  day         date        NOT NULL,
  scope_key   text        NOT NULL,
  last_seq    bigint      NOT NULL CHECK (last_seq > 0),
  anchor_hash bytea       NOT NULL CHECK (length(anchor_hash) = 32),
  exported_at timestamptz NULL,
  PRIMARY KEY (day, scope_key)
);
CREATE INDEX ix_audit_anchor_scope ON audit.anchors (scope_key, last_seq);

ALTER TABLE audit.anchors ENABLE ROW LEVEL SECURITY;
ALTER TABLE audit.anchors FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON audit.anchors FOR SELECT TO synvro_app
  USING (scope_key = NULLIF(current_setting('app.organization_id', true), ''));
CREATE POLICY platform_read ON audit.anchors FOR SELECT TO synvro_platform USING (true);
CREATE POLICY platform_add ON audit.anchors FOR INSERT TO synvro_platform WITH CHECK (true);
CREATE POLICY owner_writes ON audit.anchors TO CURRENT_USER USING (true) WITH CHECK (true);
GRANT SELECT ON audit.anchors TO synvro_app, synvro_platform;
GRANT INSERT ON audit.anchors TO synvro_platform;
