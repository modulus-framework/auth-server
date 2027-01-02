// Scopes screen (FR-CON-004, spec 008 FR-APP-005). A scope is registered here before an application or a resource can be given it; the title and description are what the
// consent screen shows. The organization id comes from the session and travels only in the path. The server decides every permission; the buttons only follow it (FR-CON-002).
import { createAdminApplicationsClient, type CsrfProvider, type Scope } from "@synvro/shared/api";
import { parseProblem } from "@synvro/shared/problem-details";
import { retryOnceOnCsrfInvalid, runWithStepUp, type OperationResult } from "@synvro/shared/step-up";
import { useCallback, useEffect, useMemo, useState, type FormEvent, type ReactNode } from "react";
import { rewriteToBff } from "../../lib/adminClient.js";
import { PageHeader } from "../../ui/PageHeader.js";
import { ConfirmDialog } from "../../ui/ConfirmDialog.js";
import { ClaimMappings, toClaims, toRows, type ClaimRow } from "./ClaimMappings.js";

export interface ScopesScreenProps {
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
type Form = { name: string; displayName: string; description: string; consentRequired: boolean; claims: ClaimRow[]; permissions: string };
/** The scope being edited, with the version (`ETag`) an update has to name. */
type Editing = Form & { etag: string; loadedClaims: string };

const EMPTY: Form = { name: "", displayName: "", description: "", consentRequired: false, claims: [], permissions: "" };

/** Permission keys typed with spaces or commas between them. */
const keys = (text: string): string[] => text.split(/[\s,]+/).filter((key) => key !== "");

async function signInAgain(): Promise<void> {
  window.location.assign(`/bff/login?returnTo=${encodeURIComponent(window.location.pathname)}&reauthenticate=true`);
}

export function ScopesScreen({ organizationId, getCsrfToken, canCreate, canUpdate, canDelete, reauthenticate = signInAgain, refreshSession = async () => undefined }: ScopesScreenProps): ReactNode {
  const client = useMemo(
    () => createAdminApplicationsClient({ getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff((input, init) => globalThis.fetch(input, init)) }),
    [getCsrfToken],
  );
  const [items, setItems] = useState<Scope[] | null>(null);
  const [next, setNext] = useState<string | null>(null);
  const [failure, setFailure] = useState<Failure | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [form, setForm] = useState<Form>(EMPTY);
  const [editing, setEditing] = useState<Editing | null>(null);
  const [deleting, setDeleting] = useState<Scope | null>(null);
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
        const { data, error, response } = await client.GET("/admin/v1/organizations/{organizationId}/scopes", {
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

  /** Reads one scope with its version, so that an update cannot overwrite a change made since. */
  async function edit(name: string): Promise<void> {
    setFailure(null);
    setNotice(null);
    try {
      const { data, error, response } = await client.GET("/admin/v1/organizations/{organizationId}/scopes/{name}", { params: { path: { organizationId, name } } });
      if (data === undefined) {
        fail(error, response);
        return;
      }
      const claims = toRows(data.claims ?? []);
      setEditing({
        name: data.name,
        displayName: data.displayName ?? "",
        description: data.description ?? "",
        consentRequired: data.consentRequired,
        claims,
        permissions: (data.requiredPermissions ?? []).join(" "),
        loadedClaims: JSON.stringify(toClaims(claims)),
        etag: response.headers.get("etag") ?? "",
      });
    } catch {
      fail(null);
    }
  }

  async function create(event: FormEvent): Promise<void> {
    event.preventDefault();
    // One key for all attempts of this submission, so a retry cannot create twice.
    const key = crypto.randomUUID();
    const { claims, permissions, ...texts } = form;
    const done = await change(() =>
      client.POST("/admin/v1/organizations/{organizationId}/scopes", {
        params: { path: { organizationId }, header: { "Idempotency-Key": key } },
        body: { ...texts, name: form.name.trim(), ...(claims.length > 0 ? { claims: toClaims(claims) } : {}), ...(keys(permissions).length > 0 ? { requiredPermissions: keys(permissions) } : {}) },
      }),
    );
    if (!done) return;
    setForm(EMPTY);
    setCreating(false);
    await load();
  }

  async function save(event: FormEvent, current: Editing): Promise<void> {
    event.preventDefault();
    // Sent only when changed: giving claims needs a recent sign-in, and an edit of the texts alone should not ask for one.
    const claims = toClaims(current.claims);
    const changed = JSON.stringify(claims) !== current.loadedClaims;
    const done = await change(() =>
      client.PATCH("/admin/v1/organizations/{organizationId}/scopes/{name}", {
        params: { path: { organizationId, name: current.name }, header: { "If-Match": current.etag } },
        // An empty text clears it.
        body: { name: current.name, displayName: current.displayName, description: current.description, consentRequired: current.consentRequired, requiredPermissions: keys(current.permissions), ...(changed ? { claims } : {}) },
      }),
    );
    if (!done) return;
    setEditing(null);
    setNotice("Scope saved.");
    await load();
  }

  async function remove(scope: Scope): Promise<void> {
    const done = await change(() => client.DELETE("/admin/v1/organizations/{organizationId}/scopes/{name}", { params: { path: { organizationId, name: scope.name } } }));
    if (!done) return;
    if (editing?.name === scope.name) setEditing(null);
    await load();
  }

  const listed = !creating && editing === null;
  const list = () => {
    setCreating(false);
    setEditing(null);
  };

  return (
    <section aria-labelledby="scopes-heading">
      {listed ? (
        <PageHeader
          id="scopes-heading"
          title="Scopes"
          description="A scope is registered here before an application or a resource can be given it. People see its title and description when they are asked to consent."
          actions={
            canCreate && (
              <button type="button" className="primary" onClick={() => setCreating(true)}>
                New scope
              </button>
            )
          }
        />
      ) : (
        <PageHeader id="scopes-heading" title={editing === null ? "New scope" : `Edit ${editing.name}`} back={{ label: "Scopes", onClick: list }} />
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
            <button type="button" onClick={() => void edit(editing.name)}>
              Reload scope
            </button>
          )}
        </div>
      )}
      {notice !== null && <p role="status">{notice}</p>}
      {items === null && failure === null && <p aria-busy="true">Loading…</p>}
      {listed && items !== null && items.length > 0 && (
        <table>
          <caption className="sr-only">Scopes of this organization</caption>
          <thead>
            <tr>
              <th scope="col">Name</th>
              <th scope="col">Title</th>
              <th scope="col">Description</th>
              <th scope="col">Consent</th>
              <th scope="col">Claims</th>
              <th scope="col">Only for holders of</th>
              <th scope="col">Actions</th>
            </tr>
          </thead>
          <tbody>
            {items.map((s) => (
              <tr key={s.name}>
                <td>
                  <code>{s.name}</code>
                </td>
                <td>{s.builtIn ? "Built in" : (s.displayName ?? "none")}</td>
                <td>{s.description ?? ""}</td>
                <td>{s.consentRequired ? "Required" : ""}</td>
                <td>{(s.claims ?? []).map((c) => c.claim).join(", ")}</td>
                <td>{(s.requiredPermissions ?? []).join(", ")}</td>
                <td>
                  {!s.builtIn && canUpdate && (
                    <button type="button" aria-label={`Edit ${s.name}`} onClick={() => void edit(s.name)}>
                      Edit
                    </button>
                  )}
                  {!s.builtIn && canDelete && (
                    <button type="button" disabled={busy} aria-label={`Delete ${s.name}`} onClick={() => setDeleting(s)}>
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
        <form aria-label={`Edit ${editing.name}`} onSubmit={(e) => void save(e, editing)}>
          <label>
            Title shown to people (optional)
            <input value={editing.displayName} onChange={(e) => setEditing({ ...editing, displayName: e.target.value })} maxLength={100} />
          </label>
          <label>
            Description shown to people (optional)
            <input value={editing.description} onChange={(e) => setEditing({ ...editing, description: e.target.value })} maxLength={500} />
          </label>
          <label>
            <input type="checkbox" checked={editing.consentRequired} onChange={(e) => setEditing({ ...editing, consentRequired: e.target.checked })} />
            People must approve this scope
          </label>
          <p>They are asked once, even for applications that otherwise do not ask. It applies from their next sign-in to the application.</p>
          <label>
            Required permissions (optional)
            <input value={editing.permissions} onChange={(e) => setEditing({ ...editing, permissions: e.target.value })} placeholder="orders.view orders.edit" />
          </label>
          <p>Only people who hold one of these are given the scope. Applications acting on their own are not affected.</p>
          <ClaimMappings rows={editing.claims} onChange={(claims) => setEditing({ ...editing, claims })} />
          <button type="submit" disabled={busy}>
            Save scope
          </button>
          <button type="button" onClick={list}>
            Cancel
          </button>
        </form>
      )}
      {creating && (
        <form onSubmit={(e) => void create(e)}>
          <label>
            Name (cannot be changed later)
            <input value={form.name} onChange={(e) => setForm({ ...form, name: e.target.value })} maxLength={64} placeholder="orders.read" required />
          </label>
          <label>
            Title shown to people (optional)
            <input value={form.displayName} onChange={(e) => setForm({ ...form, displayName: e.target.value })} maxLength={100} />
          </label>
          <label>
            Description shown to people (optional)
            <input value={form.description} onChange={(e) => setForm({ ...form, description: e.target.value })} maxLength={500} />
          </label>
          <label>
            <input type="checkbox" checked={form.consentRequired} onChange={(e) => setForm({ ...form, consentRequired: e.target.checked })} />
            People must approve this scope
          </label>
          <p>They are asked once, even for applications that otherwise do not ask.</p>
          <label>
            Required permissions (optional)
            <input value={form.permissions} onChange={(e) => setForm({ ...form, permissions: e.target.value })} placeholder="orders.view orders.edit" />
          </label>
          <p>Only people who hold one of these are given the scope. Applications acting on their own are not affected.</p>
          <ClaimMappings rows={form.claims} onChange={(claims) => setForm({ ...form, claims })} />
          <button type="submit" disabled={busy}>
            Create scope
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
          body="Nothing can be given this scope until it is registered again. A scope that an application or a resource holds is not deleted."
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
