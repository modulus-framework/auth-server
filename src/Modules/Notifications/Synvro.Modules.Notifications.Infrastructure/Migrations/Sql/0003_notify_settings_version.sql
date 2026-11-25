-- Optimistic concurrency for the SMTP settings (If-Match on putEmailSettings).
ALTER TABLE notify.email_settings ADD COLUMN row_version integer NOT NULL DEFAULT 1;
