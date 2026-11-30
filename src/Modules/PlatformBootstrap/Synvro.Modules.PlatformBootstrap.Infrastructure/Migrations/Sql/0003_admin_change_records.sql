-- Module 002, FR-FND-009 (gap G-39): the hosts' login can create a platform administrator with plain SQL. It cannot do so unnoticed. Forward-only (expand).

-- When the role, status or user of the row last changed, by the database's clock. NULL for rows unchanged since this migration.
ALTER TABLE platform.platform_admins ADD COLUMN change_recorded_at timestamptz NULL;

-- SECURITY INVOKER on purpose: current_user is whoever writes.
CREATE FUNCTION platform.stamp_admin_change() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog AS $$
BEGIN
  IF current_user IN ('synvro_app', 'synvro_platform') THEN
    IF (TG_OP = 'INSERT' AND NEW.change_recorded_at IS NOT NULL) OR (TG_OP = 'UPDATE' AND NEW.change_recorded_at IS DISTINCT FROM OLD.change_recorded_at) THEN
      RAISE EXCEPTION 'the hosts cannot write this column';
    END IF;
  END IF;
  IF TG_OP = 'INSERT' THEN
    NEW.change_recorded_at := clock_timestamp();
  ELSIF (NEW.role, NEW.status, NEW.user_ref) IS DISTINCT FROM (OLD.role, OLD.status, OLD.user_ref) THEN
    NEW.change_recorded_at := clock_timestamp();
  END IF;
  RETURN NEW;
END
$$;
CREATE TRIGGER stamp_admin_change BEFORE INSERT OR UPDATE ON platform.platform_admins FOR EACH ROW EXECUTE FUNCTION platform.stamp_admin_change();

-- The platform trail's own record, whatever the host records or leaves out: a fixed action, the row's id and its role now.
CREATE FUNCTION platform.record_admin_change() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
BEGIN
  IF TG_OP = 'UPDATE' THEN
    IF (NEW.role, NEW.status, NEW.user_ref) IS NOT DISTINCT FROM (OLD.role, OLD.status, OLD.user_ref) THEN
      RETURN NULL;
    END IF;
  END IF;
  INSERT INTO core.outbox_messages (id, organization_id, type, payload, correlation_id, created_at)
  VALUES (gen_random_uuid(), NULL, 'audit.recorded',
    jsonb_build_object('action', 'platform.admin.change_recorded', 'actor', jsonb_build_object('type', 'system'),
      'target', jsonb_build_object('type', 'platform_admin', 'id', NEW.id), 'roles', jsonb_build_array(NEW.role)),
    replace(NEW.id::text, '-', ''), now());
  RETURN NULL;
END
$$;
REVOKE ALL ON FUNCTION platform.record_admin_change() FROM PUBLIC;
CREATE TRIGGER record_admin_change AFTER INSERT OR UPDATE ON platform.platform_admins FOR EACH ROW EXECUTE FUNCTION platform.record_admin_change();
