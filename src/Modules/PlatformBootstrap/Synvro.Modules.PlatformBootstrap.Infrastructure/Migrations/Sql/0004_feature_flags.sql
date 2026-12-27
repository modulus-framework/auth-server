-- Module 002, FR-API-006 / FR-PLT-004: platform feature flags. Platform scope (no RLS, no grant to synvro_app), like the other tables of this schema.
CREATE TABLE platform.feature_flags (
  key         text        COLLATE "C" PRIMARY KEY CHECK (key ~ '^[a-z][a-z0-9._-]{0,63}$'),
  enabled     boolean     NOT NULL DEFAULT false,
  description text        NULL CHECK (char_length(description) <= 200),
  updated_by  uuid        NULL,
  updated_at  timestamptz NOT NULL DEFAULT now()
);
GRANT SELECT, INSERT, UPDATE, DELETE ON platform.feature_flags TO synvro_platform;
