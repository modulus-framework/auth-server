-- Module 007, FR-AUT-004 / AS-AUT-05: delivery queue of OIDC Back-Channel Logout 1.0 logout tokens.
-- One row per (session, application). The signed logout token is stored only until the delivery finishes (delivered or dead), then cleared; it is short-lived (5 minutes) and bound to one audience.
CREATE TABLE protocol.backchannel_logout_deliveries (
  id               uuid        PRIMARY KEY,
  organization_id  uuid        NOT NULL,
  session_id       uuid        NOT NULL,
  client_id        text        NOT NULL,
  endpoint         text        NOT NULL,
  logout_token     text,
  status           text        NOT NULL CHECK (status IN ('Pending', 'Delivered', 'Dead')),
  attempts         integer     NOT NULL DEFAULT 0,
  next_attempt_at  timestamptz NOT NULL,
  expires_at       timestamptz NOT NULL,
  last_error       text,
  created_at       timestamptz NOT NULL DEFAULT now(),
  completed_at     timestamptz,
  UNIQUE (organization_id, session_id, client_id)
);
CREATE INDEX ix_backchannel_due ON protocol.backchannel_logout_deliveries (next_attempt_at) WHERE status = 'Pending';
CREATE INDEX ix_backchannel_completed ON protocol.backchannel_logout_deliveries (organization_id, completed_at) WHERE completed_at IS NOT NULL;

ALTER TABLE protocol.backchannel_logout_deliveries ENABLE ROW LEVEL SECURITY;
ALTER TABLE protocol.backchannel_logout_deliveries FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON protocol.backchannel_logout_deliveries TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON protocol.backchannel_logout_deliveries TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT, UPDATE, DELETE ON protocol.backchannel_logout_deliveries TO synvro_app;
GRANT SELECT ON protocol.backchannel_logout_deliveries TO synvro_platform;
