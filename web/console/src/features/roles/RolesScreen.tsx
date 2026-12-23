// Roles (FR-CON-004, spec 013). Built-in roles cannot change. The permissions offered are those the organization's roles already carry, since the server has no permission list;
// the server decides what the caller may grant. Roles are given to users on the users screen.
import { createAdminRolesClient, type CsrfProvider, type Role } from "@synvro/shared/api";
import { parseProblem } from "@synvro/shared/problem-details";
import { retryOnceOnCsrfInvalid, runWithStepUp, type OperationResult } from "@synvro/shared/step-up";
import { useCallback, useEffect, useMemo, useState, type FormEvent, type ReactNode } from "react";
import { rewriteToBff } from "../../lib/adminClient.js";
import { PageHeader } from "../../ui/PageHeader.js";
import { ConfirmDialog } from "../../ui/ConfirmDialog.js";

export interface RolesScreenProps {
  organizationId: string;
  getCsrfToken: CsrfProvider;
  canManage: boolean;
  reauthenticate?: () => Promise<void>;
  refreshSession?: () => Promise<void>;
}

async function signInAgain(): Promise<void> {
  window.location.assign(`/bff/login?returnTo=${encodeURIComponent(window.location.pathname)}&reauthenticate=true`);
}

export function RolesScreen({ organizationId, getCsrfToken, canManage, reauthenticate = signInAgain, refreshSession = async () => undefined }: RolesScreenProps): ReactNode {
  const client = useMemo(
    () => createAdminRolesClient({ getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff((input, init) => globalThis.fetch(input, init)) }),
    [getCsrfToken],
  );
  const [roles, setRoles] = useState<Role[] | null>(null);
  const [next, setNext] = useState<string | null>(null);
  const [failure, setFailure] = useState<{ title: string; correlationId?: string } | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [editing, setEditing] = useState<{ id: string; etag: string } | null>(null);
  const [name, setName] = useState("");
  const [chosen, setChosen] = useState<string[]>([]);
  const [deleting, setDeleting] = useState<Role | null>(null);
  const [busy, setBusy] = useState(false);
  const [creating, setCreating] = useState(false);

  const fail = (error: unknown, status: number): void => {
    const p = parseProblem(error, status);
    setFailure({ title: p.title, ...(p.correlationId !== undefined ? { correlationId: p.correlationId } : {}) });
  };

  const load = useCallback(
    async (cursor?: string): Promise<void> => {
      try {
        const { data, error, response } = await client.GET("/admin/v1/organizations/{organizationId}/roles", {
          params: { path: { organizationId }, query: cursor === undefined ? {} : { cursor } },
        });
        if (data === undefined) {
          fail(error, response.status);
          return;
        }
        setRoles((current) => (cursor === undefined ? data.items : [...(current ?? []), ...data.items]));
        setNext(data.nextCursor ?? null);
      } catch {
        fail(null, 0);
      }
    },
    [client, organizationId],
  );

  useEffect(() => {
    void load();
  }, [load]);

  const offered = useMemo(() => [...new Set((roles ?? []).flatMap((r) => r.permissions))].sort(), [roles]);

  async function change(call: () => Promise<{ error?: unknown; response: Response }>, done: string): Promise<boolean> {
    setBusy(true);
    setFailure(null);
    setNotice(null);
    try {
      const operation = async (): Promise<OperationResult<true>> => {
        const { error, response } = await call();
        return response.ok ? { ok: true, value: true } : { ok: false, response, error };
      };
      const result = await runWithStepUp(() => retryOnceOnCsrfInvalid(operation, refreshSession), reauthenticate);
      if (!result.ok) {
        fail(result.error, result.response.status);
        return false;
      }
      setNotice(done);
      await load();
      return true;
    } catch {
      fail(null, 0);
      return false;
    } finally {
      setBusy(false);
    }
  }

  function reset(): void {
    setEditing(null);
    setCreating(false);
    setName("");
    setChosen([]);
  }

  async function edit(role: Role): Promise<void> {
    setFailure(null);
    setNotice(null);
    try {
      const { data, error, response } = await client.GET("/admin/v1/organizations/{organizationId}/roles/{roleId}", { params: { path: { organizationId, roleId: role.id } } });
      const etag = response.headers.get("etag");
      if (data === undefined || etag === null) {
        fail(error, response.status);
        return;
      }
      setEditing({ id: data.id, etag });
      setName(data.name);
      setChosen(data.permissions);
    } catch {
      fail(null, 0);
    }
  }

  async function save(event: FormEvent): Promise<void> {
    event.preventDefault();
    const body = { name, permissions: [...chosen].sort() };
    const key = crypto.randomUUID();
    const done =
      editing === null
        ? await change(() => client.POST("/admin/v1/organizations/{organizationId}/roles", { params: { path: { organizationId }, header: { "Idempotency-Key": key } }, body }), `Role ${name} created.`)
        : await change(
            () => client.PATCH("/admin/v1/organizations/{organizationId}/roles/{roleId}", { params: { path: { organizationId, roleId: editing.id }, header: { "If-Match": editing.etag } }, body }),
            `Role ${name} saved.`,
          );
    if (done) reset();
  }

  const listed = !creating && editing === null;

  return (
    <section aria-labelledby="roles-heading">
      {listed ? (
        <PageHeader
          id="roles-heading"
          title="Roles"
          description="Named sets of permissions. Give them to people on the Users screen, or to a group."
          actions={
            canManage &&
            roles !== null && (
              <button type="button" className="primary" onClick={() => setCreating(true)}>
                New role
              </button>
            )
          }
        />
      ) : (
        <PageHeader id="roles-heading" title={creating ? "New role" : "Change the role"} back={{ label: "Roles", onClick: reset }} />
      )}
      {notice !== null && <p role="status">{notice}</p>}
      {failure !== null && (
        <div role="alert">
          <p>{failure.title}</p>
          {failure.correlationId !== undefined && (
            <p>
              Error reference: <code>{failure.correlationId}</code>
            </p>
          )}
        </div>
      )}
      {roles === null && failure === null && <p aria-busy="true">Loading…</p>}
      {listed && roles !== null && (
        <table>
          <caption className="sr-only">Roles of this organization</caption>
          <thead>
            <tr>
              <th scope="col">Name</th>
              <th scope="col">Kind</th>
              <th scope="col">Permissions</th>
              <th scope="col">Actions</th>
            </tr>
          </thead>
          <tbody>
            {roles.map((role) => (
              <tr key={role.id}>
                <td>{role.name}</td>
                <td>{role.builtIn ? "Built in" : "Custom"}</td>
                <td>
                  <details>
                    <summary>{role.permissions.length} permissions</summary>
                    <ul>
                      {role.permissions.map((p) => (
                        <li key={p}>{p}</li>
                      ))}
                    </ul>
                  </details>
                </td>
                <td>
                  {canManage && !role.builtIn && (
                    <>
                      <button type="button" disabled={busy} aria-label={`Edit ${role.name}`} onClick={() => void edit(role)}>
                        Edit
                      </button>
                      <button type="button" disabled={busy} aria-label={`Delete ${role.name}`} onClick={() => setDeleting(role)}>
                        Delete
                      </button>
                    </>
                  )}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
      {listed && next !== null && (
        <button type="button" onClick={() => void load(next)}>
          Show more
        </button>
      )}
      {canManage && roles !== null && !listed && (
        <form onSubmit={(e) => void save(e)}>
          <label>
            Role name
            <input value={name} onChange={(e) => setName(e.target.value)} required autoComplete="off" />
          </label>
          <fieldset>
            <legend>Permissions</legend>
            {offered.map((p) => (
              <label key={p}>
                <input type="checkbox" checked={chosen.includes(p)} onChange={(e) => setChosen(e.target.checked ? [...chosen, p] : chosen.filter((x) => x !== p))} />
                {p}
              </label>
            ))}
          </fieldset>
          <button type="submit" disabled={busy}>
            {editing === null ? "Create role" : "Save role"}
          </button>
          <button type="button" onClick={reset}>
            Cancel
          </button>
        </form>
      )}
      {deleting !== null && (
        <ConfirmDialog
          open
          onOpenChange={(open) => {
            if (!open) setDeleting(null);
          }}
          title={`Delete ${deleting.name}?`}
          body="The role is removed from this organization."
          confirmationText={deleting.name}
          confirmLabel="Delete"
          onConfirm={() => {
            if (editing?.id === deleting.id) reset();
            const { id, name: roleName } = deleting;
            void change(() => client.DELETE("/admin/v1/organizations/{organizationId}/roles/{roleId}", { params: { path: { organizationId, roleId: id } } }), `Role ${roleName} deleted.`);
          }}
        />
      )}
    </section>
  );
}
