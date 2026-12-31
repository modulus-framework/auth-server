-- Module 008, FR-APP-005: a scope may require a person's approval, whatever the application's consent mode. Forward-only (expand).
-- Off for every existing scope, so nothing changes until an administrator sets it.

ALTER TABLE apps.scopes ADD COLUMN consent_required boolean NOT NULL DEFAULT false;
