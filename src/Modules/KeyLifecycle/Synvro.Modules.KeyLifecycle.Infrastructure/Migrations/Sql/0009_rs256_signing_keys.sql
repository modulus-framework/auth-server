-- FR-KEY-001, AS-KEY-22 (owner decision 2026-12-25): every organization also has an RS256 signing key. Its row has a purpose of its own, 'signing_rsa', because the previous release reads
-- every 'signing' row as an elliptic-curve key and would stop issuing tokens during a rolling upgrade or a rollback. Expand only: nothing existing changes.
ALTER TABLE keys.key_versions DROP CONSTRAINT key_versions_purpose_check;
ALTER TABLE keys.key_versions ADD CONSTRAINT key_versions_purpose_check CHECK (purpose IN ('signing', 'signing_rsa', 'encryption'));
