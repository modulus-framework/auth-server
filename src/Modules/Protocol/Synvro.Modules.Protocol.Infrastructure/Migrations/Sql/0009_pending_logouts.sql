-- Module 007, FR-AUT-004 / AS-USR-54: sessions whose applications are still to be told that they ended, written by the Worker, which cannot sign, and turned into logout tokens by the web host.
-- A row holds ids only. Forward-only (expand).
CREATE TABLE protocol.pending_logouts (
  id               uuid        PRIMARY KEY DEFAULT gen_random_uuid(),
  organization_id  uuid        NOT NULL,
  session_id       uuid        NOT NULL,
  client_id        text        NOT NULL,
  subject          text        NOT NULL,
  created_at       timestamptz NOT NULL DEFAULT now(),
  UNIQUE (organization_id, session_id, client_id)
);

ALTER TABLE protocol.pending_logouts ENABLE ROW LEVEL SECURITY;
ALTER TABLE protocol.pending_logouts FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON protocol.pending_logouts TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON protocol.pending_logouts TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT, DELETE ON protocol.pending_logouts TO synvro_app;
GRANT SELECT ON protocol.pending_logouts TO synvro_platform;

CREATE POLICY erasing ON protocol.pending_logouts TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON protocol.pending_logouts TO synvro_eraser;

CREATE POLICY no_new_data ON protocol.pending_logouts AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));
