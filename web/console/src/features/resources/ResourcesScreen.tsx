// Resources screen (FR-CON-004, spec 008 FR-APP-005). A resource is an audience: it owns scopes, and a token granted one of them names it in `aud`. The organization id comes
// from the session and travels only in the path. The server decides every permission; the buttons only follow it (FR-CON-002).
import { createAdminApplicationsClient, type CsrfProvider, type Resource } from "@synvro/shared/api";
import { parseProblem } from "@synvro/shared/problem-details";
import { retryOnceOnCsrfInvalid, runWithStepUp, type OperationResult } from "@synvro/shared/step-up";
import { useCallback, useEffect, useMemo, useState, type FormEvent, type ReactNode } from "react";
import { rewriteToBff } from "../../lib/adminClient.js";
import { PageHeader } from "../../ui/PageHeader.js";
import { ConfirmDialog } from "../../ui/ConfirmDialog.js";

export interface ResourcesScreenProps {
  organizationId: string;
  getCsrfToken: CsrfProvider;
  canCreate: boolean;
  canUpdate: boolean;
  canDelete: boolean;
  /** Re-authentication (step-up); defaults to the BFF login redirect. */
  reauthenticate?: () => Promise<void>;
  refreshSession?: () => Promise<void>;
}

type Failure = { title: string; code: string; stale: boolean; correlationId?: string };
type Form = { identifier: string; name: string; scopes: string; client: string };
/** The resource being edited, with the version (`ETag`) an update has to name. */
type Editing = Form & { id: string; title: string; etag: string };

const EMPTY: Form = { identifier: "", name: "", scopes: "", client: "" };

/** An update writes the whole resource, so every field is sent; `sensitive` is refused by the server until reference tokens exist and is not offered. */
const bodyOf = (form: Form) => ({
  identifier: form.identifier.trim(),
  name: form.name,
  scopes: form.scopes.split(/\s+/).filter((s) => s.length > 0),
  introspectionClientId: form.client.trim() === "" ? null : form.client.trim(),
});

async function signInAgain(): Promise<void> {
  window.location.assign(`/bff/login?returnTo=${encodeURIComponent(window.location.pathname)}&reauthenticate=true`);
}

export function ResourcesScreen({ organizationId, getCsrfToken, canCreate, canUpdate, canDelete, reauthenticate = signInAgain, refreshSession = async () => undefined }: ResourcesScreenProps): ReactNode {
  const client = useMemo(
    () => createAdminApplicationsClient({ getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff((input, init) => globalThis.fetch(input, init)) }),
    [getCsrfToken],
  );
  const [items, setItems] = useState<Resource[] | null>(null);
  const [next, setNext] = useState<string | null>(null);
  const [failure, setFailure] = useState<Failure | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [form, setForm] = useState<Form>(EMPTY);
  const [editing, setEditing] = useState<Editing | null>(null);
  const [deleting, setDeleting] = useState<Resource | null>(null);
  const [busy, setBusy] = useState(false);
  const [creating, setCreating] = useState(false);

  const fail = useCallback((error: unknown, response?: Response): void => {
    const p = parseProblem(error, response?.status ?? 0);
    setFailure({
      title: p.title,
      code: p.originalCode ?? p.code,
      stale: (response?.status ?? p.status) === 412,
      ...(p.correlationId !== undefined ? { correlationId: p.correlationId } : {}),
    });
  }, []);

  const load = useCallback(
    async (cursor?: string): Promise<void> => {
      try {
        const { data, error, response } = await client.GET("/admin/v1/organizations/{organizationId}/resources", {
          params: { path: { organizationId }, query: cursor === undefined ? {} : { cursor } },
        });
        if (data === undefined) {
          fail(error, response);
          return;
        }
        setItems((current) => (cursor === undefined ? data.items : [...(current ?? []), ...data.items]));
        setNext(data.nextCursor ?? null);
      } catch {
        fail(null);
      }
    },
    [client, organizationId, fail],
  );

  useEffect(() => {
    void load();
  }, [load]);

  /** One state change: a fresh CSRF token or a new sign-in is tried once when the server asks for it. True when it was made. */
  async function change(call: () => Promise<{ data?: unknown; error?: unknown; response: Response }>): Promise<boolean> {
    setBusy(true);
    setFailure(null);
    setNotice(null);
    try {
      const operation = async (): Promise<OperationResult<true>> => {
        const { error, response } = await call();
        return response.ok ? { ok: true, value: true } : { ok: false, response, error };
      };
      const result = await runWithStepUp(() => retryOnceOnCsrfInvalid(operation, refreshSession), reauthenticate);
      if (result.ok) return true;
      fail(result.error, result.response);
    } catch {
      fail(null);
    } finally {
      setBusy(false);
    }
    return false;
  }

  /** Reads one resource with its version, so that an update cannot overwrite a change made since. */
  async function edit(resourceId: string): Promise<void> {
    setFailure(null);
    setNotice(null);
    try {
      const { data, error, response } = await client.GET("/admin/v1/organizations/{organizationId}/resources/{resourceId}", {
        params: { path: { organizationId, resourceId } },
      });
      if (data === undefined) {
        fail(error, response);
        return;
      }
      setEditing({
        id: data.id,
        title: data.name,
        etag: response.headers.get("etag") ?? "",
        identifier: data.identifier,
        name: data.name,
        scopes: data.scopes.join(" "),
        client: data.introspectionClientId ?? "",
      });
    } catch {
      fail(null);
    }
  }

  async function create(event: FormEvent): Promise<void> {
    event.preventDefault();
    // One key for all attempts of this submission, so a retry cannot create twice.
    const key = crypto.randomUUID();
    const done = await change(() =>
      client.POST("/admin/v1/organizations/{organizationId}/resources", {
        params: { path: { organizationId }, header: { "Idempotency-Key": key } },
        body: bodyOf(form),
      }),
    );
    if (!done) return;
    setForm(EMPTY);
    setCreating(false);
    await load();
  }

  async function save(event: FormEvent, current: Editing): Promise<void> {
    event.preventDefault();
    const done = await change(() =>
      client.PATCH("/admin/v1/organizations/{organizationId}/resources/{resourceId}", {
        params: { path: { organizationId, resourceId: current.id }, header: { "If-Match": current.etag } },
        body: bodyOf(current),
      }),
    );
    if (!done) return;
    setEditing(null);
    setNotice("Resource saved.");
    await load();
  }

  async function remove(resource: Resource): Promise<void> {
    const done = await change(() =>
      client.DELETE("/admin/v1/organizations/{organizationId}/resources/{resourceId}", { params: { path: { organizationId, resourceId: resource.id } } }),
    );
    if (!done) return;
    if (editing?.id === resource.id) setEditing(null);
    await load();
  }

  const listed = !creating && editing === null;
  const list = () => {
    setCreating(false);
    setEditing(null);
  };

  return (
    <section aria-labelledby="resources-heading">
      {listed ? (
        <PageHeader
          id="resources-heading"
          title="Resources"
          description="A resource is an API of this organization. An access token granted one of its scopes names the resource as its audience."
          actions={
            canCreate && (
              <button type="button" className="primary" onClick={() => setCreating(true)}>
                New resource
              </button>
            )
          }
        />
      ) : (
        <PageHeader id="resources-heading" title={editing === null ? "New resource" : `Edit ${editing.title}`} back={{ label: "Resources", onClick: list }} />
      )}
      {failure !== null && (
        <div role="alert">
          <p>{failure.title}</p>
          <p>
            Code: <code>{failure.code}</code>
          </p>
          {failure.correlationId !== undefined && (
            <p>
              Error reference: <code>{failure.correlationId}</code>
            </p>
          )}
          {failure.stale && editing !== null && (
            <button type="button" onClick={() => void edit(editing.id)}>
              Reload resource
            </button>
          )}
        </div>
      )}
      {notice !== null && <p role="status">{notice}</p>}
      {items === null && failure === null && <p aria-busy="true">Loading…</p>}
      {listed && items !== null && items.length === 0 && <p className="empty">No resources yet.</p>}
      {listed && items !== null && items.length > 0 && (
        <table>
          <caption className="sr-only">Resources of this organization</caption>
          <thead>
            <tr>
              <th scope="col">Name</th>
              <th scope="col">Identifier</th>
              <th scope="col">Scopes</th>
              <th scope="col">Introspection client</th>
              <th scope="col">Actions</th>
            </tr>
          </thead>
          <tbody>
            {items.map((r) => (
              <tr key={r.id}>
                <td>{r.name}</td>
                <td>
                  <code>{r.identifier}</code>
                </td>
                <td>{r.scopes.join(" ")}</td>
                <td>{r.introspectionClientId ?? "none"}</td>
                <td>
                  {canUpdate && (
                    <button type="button" aria-label={`Edit ${r.name}`} onClick={() => void edit(r.id)}>
                      Edit
                    </button>
                  )}
                  {canDelete && (
                    <button type="button" disabled={busy} aria-label={`Delete ${r.name}`} onClick={() => setDeleting(r)}>
                      Delete
                    </button>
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
      {editing !== null && (
        <form aria-label={`Edit ${editing.title}`} onSubmit={(e) => void save(e, editing)}>
          <p>
            Identifier: <code>{editing.identifier}</code> (cannot be changed)
          </p>
          <label>
            Resource name
            <input value={editing.name} onChange={(e) => setEditing({ ...editing, name: e.target.value })} required />
          </label>
          <label>
            Owned scopes
            <input value={editing.scopes} onChange={(e) => setEditing({ ...editing, scopes: e.target.value })} />
          </label>
          <label>
            Client that may introspect
            <input value={editing.client} onChange={(e) => setEditing({ ...editing, client: e.target.value })} />
          </label>
          <button type="submit" disabled={busy}>
            Save resource
          </button>
          <button type="button" onClick={list}>
            Cancel
          </button>
        </form>
      )}
      {creating && (
        <form onSubmit={(e) => void create(e)}>
          <label>
            Name
            <input value={form.name} onChange={(e) => setForm({ ...form, name: e.target.value })} required />
          </label>
          <label>
            Identifier (cannot be changed later)
            <input value={form.identifier} onChange={(e) => setForm({ ...form, identifier: e.target.value })} maxLength={200} placeholder="https://api.example.com" required />
          </label>
          <label>
            Scopes (separated by spaces)
            <input value={form.scopes} onChange={(e) => setForm({ ...form, scopes: e.target.value })} />
          </label>
          <label>
            Client ID that may introspect its tokens (optional)
            <input value={form.client} onChange={(e) => setForm({ ...form, client: e.target.value })} />
          </label>
          <button type="submit" disabled={busy}>
            Create resource
          </button>
          <button type="button" onClick={list}>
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
          body="New tokens no longer name it as their audience, its introspection client can no longer check them, and its scopes become free."
          confirmationText={deleting.name}
          confirmLabel="Delete"
          onConfirm={() => {
            void remove(deleting);
          }}
        />
      )}
    </section>
  );
}
