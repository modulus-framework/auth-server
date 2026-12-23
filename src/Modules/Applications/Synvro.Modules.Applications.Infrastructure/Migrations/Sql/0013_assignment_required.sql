-- Module 008, FR-APP-004, AS-APP-08: an application can be limited to the people assigned to it (through groups, module 005). Expand only.
ALTER TABLE apps.applications ADD COLUMN assignment_required boolean NOT NULL DEFAULT false;
