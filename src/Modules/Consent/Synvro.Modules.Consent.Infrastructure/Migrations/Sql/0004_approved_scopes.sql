-- Module 012, FR-CNS-002: which of the granted scopes the person approved on the screen. A consent recorded silently (implicit mode) approves none, so a scope that requires approval is
-- still asked about. Forward-only (expand). Earlier rows start empty: asking once more is the safe reading of them.

ALTER TABLE consent.user_consents ADD COLUMN approved_scopes text[] NOT NULL DEFAULT '{}';
