-- FR-KEY-004 (G-44): a platform owner revokes a key of another organization inside the command's own transaction, as synvro_platform for that statement only (SET LOCAL ROLE ... RESET ROLE).
-- The platform_scope policies already allow every row; only the table privileges were missing. No DELETE, and key_events stay insert-only.
GRANT UPDATE ON keys.key_versions TO synvro_platform;
GRANT INSERT ON keys.key_versions, keys.key_events TO synvro_platform;
