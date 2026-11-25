-- Module 010, FR-MFA-002 (owner decision): the failure counter is consecutive, not windowed; locks are progressive (computed by the application, ends by itself).
ALTER TABLE mfa.totp_factors DROP COLUMN failure_window_start;
