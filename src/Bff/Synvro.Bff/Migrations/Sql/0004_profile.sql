-- The Account Portal's BFF shares this table with the Console's (spec 018 proposal D4). A row belongs to one profile and a cookie of the other never opens it: the lookup names the profile,
-- and the sealed payload is bound to it too. Existing rows are the Console's. Forward-only, runs as the migrator (owner) role.
ALTER TABLE bff.sessions ADD COLUMN profile text NOT NULL DEFAULT 'console' CHECK (profile IN ('console', 'account'));
