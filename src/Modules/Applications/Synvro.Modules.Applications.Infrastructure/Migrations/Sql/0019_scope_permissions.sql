-- Module 008, FR-APP-005 (docs/requirements/proposal-scopes.md point 6): a person is granted a scope only while holding one of the permissions it names. Forward-only (expand).
-- Empty for every existing scope, so nothing changes until an administrator sets it. The table's policies and grants cover the column.

ALTER TABLE apps.scopes ADD COLUMN required_permissions text[] NOT NULL DEFAULT '{}';
