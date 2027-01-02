-- FR-SES-004: a session whose sign-in came from a browser or network not used for the account before. Forward-only (expand).

ALTER TABLE sessions.sessions ADD COLUMN unusual boolean NOT NULL DEFAULT false;
