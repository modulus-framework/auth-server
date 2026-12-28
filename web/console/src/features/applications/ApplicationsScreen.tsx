// Applications screen (FR-CON-004, spec 008). The organization id comes from the session and travels only in the path. A client secret is held in this component's state
// until the administrator says it is saved; it is never stored or logged. The server decides every permission; the buttons only follow it (FR-CON-002).
import { createAdminApplicationsClient, type Application, type CsrfProvider } from "@synvro/shared/api";
import { parseProblem } from "@synvro/shared/problem-details";
import { retryOnceOnCsrfInvalid, runWithStepUp, type OperationResult } from "@synvro/shared/step-up";
import { useCallback, useEffect, useMemo, useState, type FormEvent, type ReactNode } from "react";
import { rewriteToBff } from "../../lib/adminClient.js";
import { PageHeader } from "../../ui/PageHeader.js";
import { StatusBadge } from "../../ui/StatusBadge.js";
import { ApplicationEditor } from "./ApplicationEditor.js";
import { ConfirmDialog } from "../../ui/ConfirmDialog.js";

export interface ApplicationsScreenProps {
  organizationId: string;
  getCsrfToken: CsrfProvider;
  canCreate: boolean;
  canUpdate: boolean;
  canRotate: boolean;
  canAssign?: boolean;
  canDelete?: boolean;
  /** Re-authentication (step-up); defaults to the BFF login redirect. */
  reauthenticate?: () => Promise<void>;
  refreshSession?: () => Promise<void>;
}

type Pending = { kind: "deactivate" | "rotate" | "delete"; application: Application };

const TYPES = [
  ["web", "Web application with a server"],
  ["spa", "Single-page application"],
  ["native", "Desktop application"],
  ["mobile", "Mobile application"],
  ["m2m", "Machine to machine"],
] as const;

const lines = (value: string): string[] => value.split(/\s+/).filter((v) => v.length > 0);

async function signInAgain(): Promise<void> {
  window.location.assign(`/bff/login?returnTo=${encodeURIComponent(window.location.pathname)}&reauthenticate=true`);
}

export function ApplicationsScreen({ organizationId, getCsrfToken, canCreate, canUpdate, canRotate, canAssign = false, canDelete = false, reauthenticate = signInAgain, refreshSession = async () => undefined }: ApplicationsScreenProps): ReactNode {
  const client = useMemo(
    () => createAdminApplicationsClient({ getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff((input, init) => globalThis.fetch(input, init)) }),
    [getCsrfToken],
  );
  const [items, setItems] = useState<Application[] | null>(null);
  const [next, setNext] = useState<string | null>(null);
  const [failure, setFailure] = useState<{ title: string; correlationId?: string } | null>(null);
  const [secret, setSecret] = useState<{ name: string; clientId: string; value: string } | null>(null);
  const [pending, setPending] = useState<Pending | null>(null);
  const [busy, setBusy] = useState(false);
  const [editing, setEditing] = useState<string | null>(null);
  const [creating, setCreating] = useState(false);
  const [name, setName] = useState("");
  const [type, setType] = useState<(typeof TYPES)[number][0]>("web");
  const [redirects, setRedirects] = useState("");
  const [scopes, setScopes] = useState("openid profile");
  const [firstParty, setFirstParty] = useState(false);
  const [everyTime, setEveryTime] = useState(false);

  const fail = (error: unknown, response?: Response): void => {
    const p = parseProblem(error, response?.status ?? 0);
    setFailure({ title: p.title, ...(p.correlationId !== undefined ? { correlationId: p.correlationId } : {}) });
  };

  const load = useCallback(
    async (cursor?: string): Promise<void> => {
      try {
        const { data, error, response } = await client.GET("/admin/v1/organizations/{organizationId}/applications", {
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
    [client, organizationId],
  );

  useEffect(() => {
    void load();
  }, [load]);

  /** One state change: a fresh CSRF token or a new sign-in is tried once when the server asks for it. */
  async function change<T>(call: () => Promise<{ data?: T; error?: unknown; response: Response }>): Promise<T | null> {
    setBusy(true);
    setFailure(null);
    try {
      const operation = async (): Promise<OperationResult<T>> => {
        const { data, error, response } = await call();
        // A deletion answers 204, with no body.
        return response.ok ? { ok: true, value: (data ?? true) as T } : { ok: false, response, error };
      };
      const result = await runWithStepUp(() => retryOnceOnCsrfInvalid(operation, refreshSession), reauthenticate);
      if (result.ok) return result.value;
      fail(result.error, result.response);
    } catch {
      fail(null);
    } finally {
      setBusy(false);
    }
    return null;
  }

  async function register(event: FormEvent): Promise<void> {
    event.preventDefault();
    // One key for all attempts of this submission, so a retry cannot register twice.
    const key = crypto.randomUUID();
    const created = await change(() =>
      client.POST("/admin/v1/organizations/{organizationId}/applications", {
        params: { path: { organizationId }, header: { "Idempotency-Key": key } },
        body: {
          name,
          type,
          redirectUris: lines(redirects),
          scopes: lines(scopes),
          firstParty,
          consentMode: everyTime ? "explicit-every-time" : firstParty ? "implicit" : "required",
        },
      }),
    );
    if (created === null) return;
    if (typeof created.clientSecret === "string") setSecret({ name: created.application.name, clientId: created.application.clientId, value: created.clientSecret });
    setName("");
    setRedirects("");
    setCreating(false);
    await load();
  }

  async function setStatus(application: Application, action: "activate" | "deactivate"): Promise<void> {
    const params = { path: { organizationId, appId: application.id } };
    const done = await change(() =>
      action === "activate"
        ? client.POST("/admin/v1/organizations/{organizationId}/applications/{appId}:activate", { params })
        : client.POST("/admin/v1/organizations/{organizationId}/applications/{appId}:deactivate", { params }),
    );
    if (done !== null) await load();
  }

  async function remove(application: Application): Promise<void> {
    const done = await change(() => client.DELETE("/admin/v1/organizations/{organizationId}/applications/{appId}", { params: { path: { organizationId, appId: application.id } } }));
    if (done === null) return;
    if (editing === application.id) setEditing(null);
    await load();
  }

  async function rotate(application: Application): Promise<void> {
    const key = crypto.randomUUID();
    const credential = await change(() =>
      client.POST("/admin/v1/organizations/{organizationId}/applications/{appId}/credentials", {
        params: { path: { organizationId, appId: application.id }, header: { "Idempotency-Key": key } },
        body: { overlapHours: 24 },
      }),
    );
    if (credential?.secret !== undefined) setSecret({ name: application.name, clientId: application.clientId, value: credential.secret });
  }

  const edited = editing === null ? undefined : items?.find((a) => a.id === editing);
  const listed = !creating && editing === null;
  const list = () => {
    setCreating(false);
    setEditing(null);
  };

  return (
    <section aria-labelledby="applications-heading">
      {listed ? (
        <PageHeader
          id="applications-heading"
          title="Applications"
          description="What signs people in through this organization, and how."
          actions={
            canCreate && (
              <button type="button" className="primary" onClick={() => setCreating(true)}>
                New application
              </button>
            )
          }
        />
      ) : (
        <PageHeader id="applications-heading" title={creating ? "New application" : (edited?.name ?? "Application")} back={{ label: "Applications", onClick: list }} />
      )}
      {secret !== null && (
        <div role="status" className="card">
          <p>
            Client secret of <strong>{secret.name}</strong> (client ID <code>{secret.clientId}</code>). It is shown only now: copy it to a safe place.
          </p>
          <p>
            <code>{secret.value}</code>
          </p>
          <button type="button" onClick={() => setSecret(null)}>
            I have saved the secret
          </button>
        </div>
      )}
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
      {items === null && failure === null && <p aria-busy="true">Loading…</p>}
      {listed && items !== null && items.length === 0 && <p className="empty">No applications yet.</p>}
      {listed && items !== null && items.length > 0 && (
        <table>
          <caption className="sr-only">Applications of this organization</caption>
          <thead>
            <tr>
              <th scope="col">Name</th>
              <th scope="col">Client ID</th>
              <th scope="col">Type</th>
              <th scope="col">Consent</th>
              <th scope="col">Status</th>
              <th scope="col">Actions</th>
            </tr>
          </thead>
          <tbody>
            {items.map((a) => (
              <tr key={a.id}>
                <td>{a.name}</td>
                <td>
                  <code>{a.clientId}</code>
                </td>
                <td>{a.type}</td>
                <td>{a.consentMode}</td>
                <td>
                  <StatusBadge status={a.status} />
                </td>
                <td>
                  {canUpdate && (
                    <button type="button" aria-label={`Edit ${a.name}`} onClick={() => setEditing(a.id)}>
                      Edit
                    </button>
                  )}
                  {canUpdate && a.status === "Active" && (
                    <button type="button" disabled={busy} aria-label={`Deactivate ${a.name}`} onClick={() => setPending({ kind: "deactivate", application: a })}>
                      Deactivate
                    </button>
                  )}
                  {canUpdate && a.status === "Disabled" && (
                    <button type="button" disabled={busy} aria-label={`Activate ${a.name}`} onClick={() => void setStatus(a, "activate")}>
                      Activate
                    </button>
                  )}
                  {canDelete && a.status === "Disabled" && (
                    <button type="button" disabled={busy} aria-label={`Delete ${a.name}`} onClick={() => setPending({ kind: "delete", application: a })}>
                      Delete
                    </button>
                  )}
                  {canRotate && (a.type === "web" || a.type === "m2m" || a.type === "service" || a.type === "api") && (
                    <button type="button" disabled={busy} aria-label={`New secret for ${a.name}`} onClick={() => setPending({ kind: "rotate", application: a })}>
                      New secret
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
        <ApplicationEditor
          key={editing}
          organizationId={organizationId}
          appId={editing}
          canRotate={canRotate}
          canAssign={canAssign}
          onSecret={(value) => {
            const app = items?.find((a) => a.id === editing);
            if (app) setSecret({ name: app.name, clientId: app.clientId, value });
          }}
          getCsrfToken={getCsrfToken}
          reauthenticate={reauthenticate}
          refreshSession={refreshSession}
          saved={() => void load()}
        />
      )}
      {creating && (
        <form onSubmit={(e) => void register(e)}>
          <label>
            Name
            <input value={name} onChange={(e) => setName(e.target.value)} maxLength={100} required />
          </label>
          <label>
            Type
            <select value={type} onChange={(e) => setType(e.target.value as typeof type)}>
              {TYPES.map(([value, label]) => (
                <option key={value} value={value}>
                  {label}
                </option>
              ))}
            </select>
          </label>
          <label>
            Redirect URIs (one per line)
            <textarea value={redirects} onChange={(e) => setRedirects(e.target.value)} rows={3} />
          </label>
          <label>
            Scopes (separated by spaces)
            <input value={scopes} onChange={(e) => setScopes(e.target.value)} />
          </label>
          <label>
            <input type="checkbox" checked={firstParty} onChange={(e) => setFirstParty(e.target.checked)} />
            Our own application (no consent screen)
          </label>
          <label>
            <input type="checkbox" checked={everyTime} onChange={(e) => setEveryTime(e.target.checked)} />
            Ask for consent at every sign-in
          </label>
          <button type="submit" disabled={busy}>
            Register application
          </button>
          <button type="button" onClick={list}>
            Cancel
          </button>
        </form>
      )}
      {pending !== null && (
        <ConfirmDialog
          open
          onOpenChange={(open) => {
            if (!open) setPending(null);
          }}
          title={{ deactivate: `Deactivate ${pending.application.name}?`, rotate: `New secret for ${pending.application.name}?`, delete: `Delete ${pending.application.name}?` }[pending.kind]}
          body={
            {
              deactivate: "Nobody can sign in through it and its tokens stop working. Deactivating the Account Portal's client closes the portal; the server refuses to deactivate the Console's own sign-in client.",
              rotate: "The current secret keeps working for 24 hours, then only the new one.",
              delete: "This cannot be undone. The application disappears from the lists, its secrets are revoked and its client ID can never be used again.",
            }[pending.kind]
          }
          confirmationText={pending.application.name}
          confirmLabel={{ deactivate: "Deactivate", rotate: "Create new secret", delete: "Delete" }[pending.kind]}
          onConfirm={() => {
            const { kind, application } = pending;
            void (kind === "deactivate" ? setStatus(application, "deactivate") : kind === "rotate" ? rotate(application) : remove(application));
          }}
        />
      )}
    </section>
  );
}
