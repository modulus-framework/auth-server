-- Module 011, FR-FND-010 (AS-SES-32): ended sessions are deleted after their retention period, by the retention identity only. Forward-only (expand).
-- The database itself holds the limits: nothing but a session that ended more than a day ago, and nothing of an organization under legal hold.

GRANT USAGE ON SCHEMA sessions TO synvro_retention;
CREATE POLICY retention_read ON sessions.sessions FOR SELECT TO synvro_retention USING (true);
CREATE POLICY retention_delete ON sessions.sessions FOR DELETE TO synvro_retention
  USING (LEAST(revoked_at, absolute_expires_at) < now() - interval '1 day' AND NOT organizations.under_legal_hold(organization_id));
-- No token hash, no user.
GRANT SELECT (id, organization_id, revoked_at, absolute_expires_at), DELETE ON sessions.sessions TO synvro_retention;
CREATE INDEX ix_sessions_ended ON sessions.sessions ((LEAST(revoked_at, absolute_expires_at)));
