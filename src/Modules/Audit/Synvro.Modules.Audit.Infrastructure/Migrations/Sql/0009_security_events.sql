-- Module 015, FR-AUD-005: security events, raised by the database from each audit record as it is stored, so that no writer can leave one out. Forward-only (expand).
-- Raised: the 20th failed sign-in of one account within 5 minutes (AS-AUD-07), a refresh token presented again, a revoked signing key. The application role only reads.

CREATE TABLE audit.security_events (
  id              uuid        NOT NULL DEFAULT gen_random_uuid(),
  organization_id uuid        NOT NULL,
  occurred_at     timestamptz NOT NULL,
  type            text        NOT NULL CHECK (type <> ''),
  severity        text        NOT NULL CHECK (severity IN ('info', 'low', 'medium', 'high', 'critical')),
  subject_ref     text        NULL,       -- an id (user) or a key id, never a name
  data_jsonb      jsonb       NOT NULL,   -- ids and counts only
  PRIMARY KEY (id, occurred_at)
) PARTITION BY RANGE (occurred_at);

DO $$
DECLARE
  month date := date '2026-01-01';
BEGIN
  WHILE month < date '2036-01-01' LOOP
    EXECUTE format('CREATE TABLE audit.%I PARTITION OF audit.security_events FOR VALUES FROM (%L) TO (%L)',
      'security_events_' || to_char(month, 'YYYY_MM'), to_char(month, 'YYYY-MM-DD') || ' 00:00:00+00', to_char(month + interval '1 month', 'YYYY-MM-DD') || ' 00:00:00+00');
    month := month + interval '1 month';
  END LOOP;
END
$$;
CREATE TABLE audit.security_events_default PARTITION OF audit.security_events DEFAULT;

CREATE INDEX ix_security_events_time ON audit.security_events (organization_id, occurred_at DESC, id DESC);
CREATE INDEX ix_security_events_subject ON audit.security_events (organization_id, type, subject_ref, occurred_at);

ALTER TABLE audit.security_events ENABLE ROW LEVEL SECURITY;
ALTER TABLE audit.security_events FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON audit.security_events FOR SELECT TO synvro_app
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON audit.security_events FOR SELECT TO synvro_platform USING (true);
CREATE POLICY owner_writes ON audit.security_events TO CURRENT_USER USING (true) WITH CHECK (true);
GRANT SELECT ON audit.security_events TO synvro_app, synvro_platform;

-- Records of one scope are appended one after another (the chain head is locked), so the counting and the "already raised" check below cannot race.
CREATE FUNCTION audit.raise_security_event() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE
  since    timestamptz := NEW.occurred_at - interval '5 minutes';
  kind     text;
  level    text;
  failures bigint;
  details  jsonb := jsonb_build_object('auditEventId', NEW.id);
BEGIN
  IF NEW.organization_id IS NULL THEN
    RETURN NULL;
  END IF;

  IF NEW.action = 'user.sign_in' AND NEW.outcome = 'failure' AND NEW.target_type = 'user' THEN
    SELECT count(*) INTO failures FROM audit.audit_events e
      WHERE e.organization_id = NEW.organization_id AND e.target_id = NEW.target_id AND e.action = 'user.sign_in' AND e.outcome = 'failure'
        AND e.occurred_at > since AND e.occurred_at <= NEW.occurred_at;
    IF failures < 20 THEN
      RETURN NULL;
    END IF;
    kind := 'login_failure_burst';
    level := 'medium';
    details := details || jsonb_build_object('count', failures);
  ELSIF NEW.action = 'token.refresh.reuse' THEN
    kind := 'refresh_reuse_detected';
    level := 'high';
  ELSIF NEW.action = 'key.revoke' AND NEW.outcome = 'success' THEN
    kind := 'key_revoked';
    level := 'high';
  ELSE
    RETURN NULL;
  END IF;

  -- One event per burst or repeated reuse; every revocation is its own event.
  IF kind <> 'key_revoked' AND EXISTS (SELECT 1 FROM audit.security_events s
      WHERE s.organization_id = NEW.organization_id AND s.type = kind AND s.subject_ref IS NOT DISTINCT FROM NEW.target_id AND s.occurred_at > since) THEN
    RETURN NULL;
  END IF;

  INSERT INTO audit.security_events (organization_id, occurred_at, type, severity, subject_ref, data_jsonb)
    VALUES (NEW.organization_id, NEW.occurred_at, kind, level, NEW.target_id, details);
  RETURN NULL;
END
$$;
REVOKE ALL ON FUNCTION audit.raise_security_event() FROM PUBLIC;

CREATE TRIGGER audit_security_events AFTER INSERT ON audit.audit_events
  FOR EACH ROW WHEN (NEW.action IN ('user.sign_in', 'token.refresh.reuse', 'key.revoke'))
  EXECUTE FUNCTION audit.raise_security_event();
