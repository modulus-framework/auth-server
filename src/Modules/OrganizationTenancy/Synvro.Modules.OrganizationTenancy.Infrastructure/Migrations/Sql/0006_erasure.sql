-- Module 001, FR-RLM-010 and FR-RLM-011: the legal hold, the start of erasure, the record of completed steps and the identity that deletes. Forward-only.

-- The role that erases. It is created without a login, so there is no password to guess or to leave at a default: an operator gives it LOGIN and a password only when switching
-- erasure on. It never bypasses row-level security and is a member of no other role. Modules grant it what their erasure steps delete.
DO $$
BEGIN
  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'synvro_eraser') THEN
    CREATE ROLE synvro_eraser NOLOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
  END IF;
END
$$;
GRANT USAGE ON SCHEMA organizations TO synvro_eraser;

ALTER TABLE organizations.organizations
  ADD COLUMN legal_hold_reason  text        NULL CHECK (length(btrim(legal_hold_reason)) BETWEEN 1 AND 500),
  ADD COLUMN erasure_started_at timestamptz NULL;

-- The point of no return holds whatever the code does: erasure starts only for an organization that is due and not held, and from then on it stays started, stays PendingDeletion
-- (until it is Deleted) and takes no hold. The database's clock decides whether the grace period has elapsed.
CREATE FUNCTION organizations.guard_erasure() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog AS $$
BEGIN
  IF OLD.erasure_started_at IS NOT NULL THEN
    IF NEW.erasure_started_at IS DISTINCT FROM OLD.erasure_started_at OR NEW.status NOT IN ('PendingDeletion', 'Deleted') OR NEW.legal_hold_reason IS NOT NULL THEN
      RAISE EXCEPTION 'the erasure of this organization has started and cannot be undone or held';
    END IF;
  ELSIF NEW.erasure_started_at IS NOT NULL THEN
    IF OLD.status <> 'PendingDeletion' OR NEW.status <> 'PendingDeletion' OR OLD.delete_after IS NULL OR OLD.delete_after > now()
       OR OLD.legal_hold_reason IS NOT NULL OR NEW.legal_hold_reason IS NOT NULL THEN
      RAISE EXCEPTION 'erasure starts only for an organization whose grace period has elapsed and that is under no legal hold';
    END IF;
  END IF;
  RETURN NEW;
END
$$;
CREATE TRIGGER guard_erasure BEFORE UPDATE ON organizations.organizations FOR EACH ROW EXECUTE FUNCTION organizations.guard_erasure();

-- What the erasing role's row-level policies ask: only an organization whose erasure has started can lose rows to it. It answers yes or no and shows nothing else of the table,
-- on which the role has no privilege.
CREATE FUNCTION organizations.erasure_started(organization uuid) RETURNS boolean
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
  SELECT EXISTS (SELECT 1 FROM organizations.organizations o WHERE o.id = organization AND o.erasure_started_at IS NOT NULL)
$$;
REVOKE ALL ON FUNCTION organizations.erasure_started(uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION organizations.erasure_started(uuid) TO synvro_eraser;

-- One row per completed step, written in the transaction that did the step. Removed with the organization at completion; the lasting evidence is in the audit trail.
CREATE TABLE organizations.erasure_steps (
  organization_id uuid        NOT NULL,
  step            text        NOT NULL CHECK (step ~ '^[a-z][a-z0-9-]{1,62}$'),
  items           bigint      NOT NULL CHECK (items >= 0),
  completed_at    timestamptz NOT NULL,
  PRIMARY KEY (organization_id, step)
);
ALTER TABLE organizations.erasure_steps ENABLE ROW LEVEL SECURITY;
ALTER TABLE organizations.erasure_steps FORCE ROW LEVEL SECURITY;
CREATE POLICY platform_scope ON organizations.erasure_steps TO synvro_platform USING (true) WITH CHECK (true);
CREATE POLICY erasing ON organizations.erasure_steps TO synvro_eraser
  USING      (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id))
  WITH CHECK (organization_id = NULLIF(current_setting('app.organization_id', true), '')::uuid AND organizations.erasure_started(organization_id));
GRANT SELECT, DELETE ON organizations.erasure_steps TO synvro_platform;
GRANT SELECT, INSERT ON organizations.erasure_steps TO synvro_eraser;
