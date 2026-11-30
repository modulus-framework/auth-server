-- Module 001, FR-RLM-013 (gap G-39): what the hosts' own login cannot force. synvro_app may enter synvro_platform, which writes this table, so a host that is taken over, or whoever
-- has its password, could otherwise make a living organization overdue, release a hold and start its erasure. Forward-only (expand).
-- The rules marked "hosts" bind those two roles; the role that migrates is not bound by them. This does not protect stored data against direct deletion by the login.

-- When the last legal hold was released, by the database's clock.
ALTER TABLE organizations.organizations ADD COLUMN legal_hold_released_at timestamptz NULL;

-- As in 0006, and: nothing starts within 7 days of a release, whoever writes the start.
CREATE OR REPLACE FUNCTION organizations.guard_erasure() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog AS $$
BEGIN
  IF OLD.erasure_started_at IS NOT NULL THEN
    IF NEW.erasure_started_at IS DISTINCT FROM OLD.erasure_started_at OR NEW.status NOT IN ('PendingDeletion', 'Deleted') OR NEW.legal_hold_reason IS NOT NULL THEN
      RAISE EXCEPTION 'the erasure of this organization has started and cannot be undone or held';
    END IF;
  ELSIF NEW.erasure_started_at IS NOT NULL THEN
    IF OLD.status <> 'PendingDeletion' OR NEW.status <> 'PendingDeletion' OR OLD.delete_after IS NULL OR OLD.delete_after > now()
       OR OLD.legal_hold_reason IS NOT NULL OR NEW.legal_hold_reason IS NOT NULL OR OLD.legal_hold_released_at > now() - interval '7 days' THEN
      RAISE EXCEPTION 'erasure starts only for an organization whose grace period has elapsed, that is under no legal hold and had none released in the last 7 days';
    END IF;
  END IF;
  RETURN NEW;
END
$$;

-- SECURITY INVOKER on purpose: current_user is whoever writes. Inside organizations.start_erasure it is the owner.
CREATE FUNCTION organizations.guard_host_writes() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog AS $$
DECLARE
  host boolean := current_user IN ('synvro_app', 'synvro_platform');
BEGIN
  IF TG_OP = 'DELETE' THEN
    -- Or one that never left Provisioning: the compensation of a failed provisioning removes it.
    IF host AND OLD.erasure_started_at IS NULL AND OLD.status <> 'Provisioning' THEN
      RAISE EXCEPTION 'an organization is removed only once its erasure has started';
    END IF;
    RETURN OLD;
  END IF;

  IF TG_OP = 'INSERT' THEN
    IF host AND (NEW.status IN ('PendingDeletion', 'Deleted') OR NEW.pending_deletion_at IS NOT NULL OR NEW.delete_after IS NOT NULL
                 OR NEW.erasure_started_at IS NOT NULL OR NEW.legal_hold_released_at IS NOT NULL) THEN
      RAISE EXCEPTION 'an organization is not created on its way to erasure';
    END IF;
    RETURN NEW;
  END IF;

  IF host THEN
    IF NEW.id IS DISTINCT FROM OLD.id OR NEW.erasure_started_at IS DISTINCT FROM OLD.erasure_started_at
       OR NEW.legal_hold_released_at IS DISTINCT FROM OLD.legal_hold_released_at THEN
      RAISE EXCEPTION 'the hosts cannot write this column';
    END IF;
    IF NEW.status = 'Provisioning' AND OLD.status <> 'Provisioning' THEN
      RAISE EXCEPTION 'no organization goes back to Provisioning';
    END IF;
    IF NEW.status = 'PendingDeletion' AND OLD.status <> 'PendingDeletion' THEN
      IF OLD.status <> 'Archived' THEN
        RAISE EXCEPTION 'deletion is requested only for an Archived organization';
      END IF;
      -- The database's times: at least 30 days pass before anything can start. A longer period asked for is kept.
      NEW.pending_deletion_at := now();
      NEW.delete_after := greatest(NEW.delete_after, now() + interval '30 days');
    ELSIF NEW.status = 'PendingDeletion'
          AND (NEW.pending_deletion_at IS DISTINCT FROM OLD.pending_deletion_at OR NEW.delete_after IS DISTINCT FROM OLD.delete_after) THEN
      RAISE EXCEPTION 'the times of a pending deletion do not change';
    ELSIF NEW.status = 'Deleted' AND OLD.status <> 'Deleted' AND OLD.erasure_started_at IS NULL THEN
      RAISE EXCEPTION 'an organization is Deleted only after its erasure';
    END IF;
  END IF;

  IF OLD.legal_hold_reason IS NOT NULL AND NEW.legal_hold_reason IS NULL THEN
    NEW.legal_hold_released_at := clock_timestamp();
  END IF;
  RETURN NEW;
END
$$;
CREATE TRIGGER guard_host_writes BEFORE INSERT OR UPDATE OR DELETE ON organizations.organizations FOR EACH ROW EXECUTE FUNCTION organizations.guard_host_writes();

-- The platform trail's own record of each deletion entered and hold released, written by the database whatever the host records or leaves out. It holds a fixed action and the id.
-- The client address of the transaction is not cleared here, unlike in 0009: the audit trail reads it at commit, also for the host's own records.
CREATE FUNCTION organizations.record_erasure_decisions() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE
  recorded text;
BEGIN
  FOREACH recorded IN ARRAY array_remove(ARRAY[
    CASE WHEN NEW.status = 'PendingDeletion' AND OLD.status <> 'PendingDeletion' THEN 'organization.erasure.deletion_recorded' END,
    CASE WHEN OLD.legal_hold_reason IS NOT NULL AND NEW.legal_hold_reason IS NULL THEN 'organization.erasure.hold_release_recorded' END], NULL)
  LOOP
    INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id, created_at)
    VALUES (gen_random_uuid(), NULL, 'audit.recorded',
      jsonb_build_object('action', recorded, 'actor', jsonb_build_object('type', 'system'), 'target', jsonb_build_object('type', 'organization', 'id', NEW.id)),
      replace(NEW.id::text, '-', ''), now());
  END LOOP;
  RETURN NULL;
END
$$;
REVOKE ALL ON FUNCTION organizations.record_erasure_decisions() FROM PUBLIC;
CREATE TRIGGER record_erasure_decisions AFTER UPDATE ON organizations.organizations FOR EACH ROW EXECUTE FUNCTION organizations.record_erasure_decisions();

-- The point of no return, for the erasing role only. NULL when the organization may not start now: not due, held, released lately, started already, unknown, or the Platform
-- Organization. The update waits for a restore under way and then looks again, so the two cannot both succeed.
CREATE FUNCTION organizations.start_erasure(organization uuid) RETURNS timestamptz
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE
  started timestamptz;
BEGIN
  UPDATE organizations.organizations o
     SET erasure_started_at = clock_timestamp(), updated_at = now(), row_version = o.row_version + 1
   WHERE o.id = organization AND o.slug <> 'platform' AND o.erasure_started_at IS NULL AND o.status = 'PendingDeletion' AND o.delete_after <= now()
     AND o.legal_hold_reason IS NULL AND (o.legal_hold_released_at IS NULL OR o.legal_hold_released_at <= now() - interval '7 days')
  RETURNING o.erasure_started_at INTO started;
  IF started IS NOT NULL THEN
    INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id, created_at)
    VALUES (gen_random_uuid(), NULL, 'audit.recorded',
      jsonb_build_object('action', 'organization.erasure.start', 'actor', jsonb_build_object('type', 'system'),
        'target', jsonb_build_object('type', 'organization', 'id', organization)),
      replace(organization::text, '-', ''), now());
  END IF;
  RETURN started;
END
$$;
REVOKE ALL ON FUNCTION organizations.start_erasure(uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION organizations.start_erasure(uuid) TO synvro_eraser;
