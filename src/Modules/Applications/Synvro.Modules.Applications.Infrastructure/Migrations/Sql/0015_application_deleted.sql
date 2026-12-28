-- FR-APP-001: a deleted application keeps its row (and so its client id), marked. The hosts still delete nothing (0009).
ALTER TABLE apps.applications DROP CONSTRAINT applications_status_check;
ALTER TABLE apps.applications ADD CONSTRAINT applications_status_check CHECK (status IN ('Active', 'Disabled', 'Deleted'));
