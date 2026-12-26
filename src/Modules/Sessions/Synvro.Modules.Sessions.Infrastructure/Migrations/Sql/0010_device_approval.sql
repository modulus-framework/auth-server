-- Module 011, FR-SES-009 (ADR-019): a challenge for approval from an existing device. It names the person, the approving device and the device approved, and keeps its nonce, which the approval's signature covers. Forward-only (expand).
ALTER TABLE sessions.device_challenges ADD COLUMN nonce text NULL;
ALTER TABLE sessions.device_challenges ADD COLUMN approver_device_id uuid NULL;
ALTER TABLE sessions.device_challenges ADD COLUMN target_device_id uuid NULL;
