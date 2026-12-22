-- Module 008, FR-APP-003 (AS-APP-06, gap G-47): the CORS origins of an application. Exact strings in canonical form, validated at write; RLS FORCE like every apps table.
-- Expand-only: a new table. It follows the erasure rules of 0007 and 0008 (nothing new once an erasure started; the eraser may read ids and delete).

CREATE TABLE apps.allowed_origins (
  id               uuid        PRIMARY KEY,
  organization_id  uuid        NOT NULL,
  application_id   uuid        NOT NULL REFERENCES apps.applications (id) ON DELETE CASCADE,
  origin           text        NOT NULL,
  UNIQUE (application_id, origin)
);

-- The CORS lookup asks "does any application of this organization list this origin".
CREATE INDEX allowed_origins_origin ON apps.allowed_origins (organization_id, origin);

ALTER TABLE apps.allowed_origins ENABLE ROW LEVEL SECURITY;
ALTER TABLE apps.allowed_origins FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON apps.allowed_origins TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON apps.allowed_origins TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT, UPDATE, DELETE ON apps.allowed_origins TO synvro_app;
GRANT SELECT ON apps.allowed_origins TO synvro_platform;

CREATE POLICY no_new_data ON apps.allowed_origins AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform
  WITH CHECK (NOT organizations.erasure_started(organization_id));

CREATE POLICY erasing ON apps.allowed_origins TO synvro_eraser
  USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT (organization_id, id), DELETE ON apps.allowed_origins TO synvro_eraser;
