-- Module 003 templates (FR-NTF-003): organization templates, versioned and immutable per version. Forward-only.
-- Built-in system templates live in code (SystemTemplates), not in rows: an organization row, when present, overrides them for its exact locale.

CREATE TABLE notify.templates (
  id              uuid        PRIMARY KEY,
  organization_id uuid        NOT NULL,
  key             text        NOT NULL,
  locale          text        NOT NULL,
  current_version integer     NOT NULL CHECK (current_version >= 1),
  created_at      timestamptz NOT NULL,
  updated_at      timestamptz NOT NULL,
  row_version     integer     NOT NULL DEFAULT 1
);
CREATE UNIQUE INDEX ux_templates_key ON notify.templates (organization_id, key, locale);

CREATE TABLE notify.template_versions (
  template_id     uuid        NOT NULL,
  organization_id uuid        NOT NULL,
  version         integer     NOT NULL CHECK (version >= 1),
  subject         text        NOT NULL,
  body_html       text        NOT NULL,
  body_text       text        NULL,
  created_by      uuid        NULL,
  created_at      timestamptz NOT NULL,
  PRIMARY KEY (template_id, version)
);

ALTER TABLE notify.templates ENABLE ROW LEVEL SECURITY;
ALTER TABLE notify.templates FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON notify.templates TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON notify.templates TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT, UPDATE ON notify.templates TO synvro_app;
GRANT SELECT ON notify.templates TO synvro_platform;

-- Append-only: no UPDATE or DELETE for the application role.
ALTER TABLE notify.template_versions ENABLE ROW LEVEL SECURITY;
ALTER TABLE notify.template_versions FORCE ROW LEVEL SECURITY;
CREATE POLICY organization_isolation ON notify.template_versions TO synvro_app
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid);
CREATE POLICY platform_scope ON notify.template_versions TO synvro_platform USING (true) WITH CHECK (true);
GRANT SELECT, INSERT ON notify.template_versions TO synvro_app;
GRANT SELECT ON notify.template_versions TO synvro_platform;
