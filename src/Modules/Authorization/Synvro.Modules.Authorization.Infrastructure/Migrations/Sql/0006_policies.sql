-- Module 013, FR-AZ-003: ABAC policies and their versions (data-model.md). Organization-scoped with RLS (FORCE). Forward-only (expand).
-- A version's content is never updated: only its state is, and it goes only with its policy.
CREATE TABLE authz.policies (
  id               uuid        PRIMARY KEY,
  organization_id  uuid        NOT NULL,
  key              text        NOT NULL CHECK (key ~ '^[a-z0-9][a-z0-9._-]{0,99}$'),
  description      text        NULL,
  active_version   integer     NULL,
  created_at       timestamptz NOT NULL DEFAULT now(),
  updated_at       timestamptz NOT NULL DEFAULT now(),
  row_version      integer     NOT NULL DEFAULT 1,
  CONSTRAINT ux_policies_key UNIQUE (organization_id, key)
);

CREATE TABLE authz.policy_versions (
  policy_id         uuid        NOT NULL REFERENCES authz.policies (id) ON DELETE CASCADE,
  organization_id   uuid        NOT NULL,
  version           integer     NOT NULL CHECK (version > 0),
  state             text        NOT NULL CHECK (state IN ('Draft', 'Tested', 'Published', 'Superseded')),
  definition_jsonb  jsonb       NOT NULL,
  hash              text        NOT NULL,
  created_by        uuid        NOT NULL,
  created_at        timestamptz NOT NULL,
  PRIMARY KEY (policy_id, version)
);
CREATE UNIQUE INDEX ux_policy_versions_published ON authz.policy_versions (policy_id) WHERE state = 'Published';

DO $$
DECLARE t text;
BEGIN
  FOREACH t IN ARRAY ARRAY['policies', 'policy_versions'] LOOP
    EXECUTE format('ALTER TABLE authz.%I ENABLE ROW LEVEL SECURITY', t);
    EXECUTE format('ALTER TABLE authz.%I FORCE ROW LEVEL SECURITY', t);
    EXECUTE format($p$CREATE POLICY organization_isolation ON authz.%I TO synvro_app
      USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)
      WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid)$p$, t);
    EXECUTE format('CREATE POLICY platform_scope ON authz.%I TO synvro_platform USING (true) WITH CHECK (true)', t);
    EXECUTE format('GRANT SELECT ON authz.%I TO synvro_platform', t);
    EXECUTE format($p$CREATE POLICY erasing ON authz.%I TO synvro_eraser
      USING (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id))$p$, t);
    EXECUTE format('CREATE POLICY no_new_data ON authz.%I AS RESTRICTIVE FOR INSERT TO synvro_app, synvro_platform WITH CHECK (NOT organizations.erasure_started(organization_id))', t);
  END LOOP;
END $$;

GRANT SELECT, INSERT, UPDATE, DELETE ON authz.policies TO synvro_app;
GRANT SELECT, INSERT ON authz.policy_versions TO synvro_app;
GRANT UPDATE (state) ON authz.policy_versions TO synvro_app;
GRANT SELECT (organization_id, id), DELETE ON authz.policies TO synvro_eraser;
GRANT SELECT (organization_id, policy_id), DELETE ON authz.policy_versions TO synvro_eraser;
