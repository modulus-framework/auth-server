-- Module 011, FR-SES-013 (AS-SES-28): the Worker finishes a sign-out of everyone. `swept_through` is the `valid_from` the sweep has completed for; a row is pending while it is null or older than `valid_from`.
-- Forward-only (expand). Sign-outs made before this migration were swept in their own request.
ALTER TABLE sessions.organization_sign_outs ADD COLUMN swept_through timestamptz;
UPDATE sessions.organization_sign_outs SET swept_through = valid_from;
