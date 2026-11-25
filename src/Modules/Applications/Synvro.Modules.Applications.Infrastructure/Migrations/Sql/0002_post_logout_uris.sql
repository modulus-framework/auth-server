-- Module 008, FR-APP-003: registered post-logout redirect URIs (RP-initiated logout, module 007 end-session). Exact strings, validated at write; RLS FORCE like every apps table.

CREATE TABLE apps.post_logout_uris (
  id               uuid        PRIMARY KEY,
  organization_id  uuid        NOT NULL,
  application_id   uuid        NOT NULL REFERENCES apps.applications (id) ON DELETE CASCADE,
  uri              text        NOT NULL,
  UNIQUE (application_id, uri)
);

ALTER TABLE apps.post_logout_uris ENABLE ROW LEVEL SECURITY;
ALTER TABLE apps.post_logout_uris FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON apps.post_logout_uris TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON apps.post_logout_uris TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT, UPDATE, DELETE ON apps.post_logout_uris TO synvro_app;
GRANT SELECT ON apps.post_logout_uris TO synvro_platform;
