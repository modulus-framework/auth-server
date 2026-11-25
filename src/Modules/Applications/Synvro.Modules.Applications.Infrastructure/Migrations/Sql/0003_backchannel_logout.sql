-- Module 008, FR-APP-003 / FR-AUT-004: OIDC Back-Channel Logout 1.0 registration (backchannel_logout_uri, backchannel_logout_session_required).
-- Expand only: both columns are additive and optional, so the previous release keeps working.
ALTER TABLE apps.applications ADD COLUMN backchannel_logout_uri text;
ALTER TABLE apps.applications ADD COLUMN backchannel_logout_session_required boolean NOT NULL DEFAULT false;
