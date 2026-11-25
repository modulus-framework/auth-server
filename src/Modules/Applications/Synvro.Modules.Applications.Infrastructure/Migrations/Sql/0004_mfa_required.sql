-- Module 008, FR-MFA-004: an application can require a second factor of everyone who signs in to it (enforcement by application). Expand only.
ALTER TABLE apps.applications ADD COLUMN mfa_required boolean NOT NULL DEFAULT false;
