// Identity providers (FR-FED-001, spec 014): the external accounts people of this organization may sign in with. The client secret is typed here and never read back.
// The organization id comes from the session and travels only in the path. The server decides every permission; the buttons only follow it (FR-CON-002).
import { createFederationClient, type CsrfProvider, type IdentityProvider } from "@synvro/shared/api";
import { parseProblem } from "@synvro/shared/problem-details";
import { retryOnceOnCsrfInvalid, runWithStepUp, type OperationResult } from "@synvro/shared/step-up";
import { useCallback, useEffect, useMemo, useState, type FormEvent, type ReactNode } from "react";
import { rewriteToBff } from "../../lib/adminClient.js";
import { ConfirmDialog } from "../../ui/ConfirmDialog.js";
import { PageHeader } from "../../ui/PageHeader.js";
import { StatusBadge } from "../../ui/StatusBadge.js";
import { ProviderMappers } from "./ProviderMappers.js";

export interface IdentityProvidersScreenProps {
  organizationId: string;
  getCsrfToken: CsrfProvider;
  canManage: boolean;
  /** Re-authentication (step-up); defaults to the BFF login redirect. */
  reauthenticate?: () => Promise<void>;
  refreshSession?: () => Promise<void>;
}

type Kind = IdentityProvider["type"];
type Policy = IdentityProvider["firstLoginPolicy"];
type Failure = { title: string; code: string; stale: boolean; correlationId?: string };

const KINDS: Record<Kind, { label: string; issuer: string }> = {
  google: { label: "Google", issuer: "https://accounts.google.com" },
  entra: { label: "Microsoft Entra ID", issuer: "https://login.microsoftonline.com/your-tenant-id/v2.0" },
  synvro: { label: "Another Synvro", issuer: "" },
  oidc: { label: "Other OpenID Connect provider", issuer: "" },
};

const POLICIES: Record<Policy, string> = {
  "link-existing-after-verified-email": "Only people who already have an account, after they sign in once",
  create: "Also make an account for a new, verified address",
  deny: "Only accounts linked already",
};

const EMPTY = { type: "google" as Kind, alias: "", displayName: "Google", issuer: KINDS.google.issuer, clientId: "", clientSecret: "", scopes: "openid profile email", policy: "link-existing-after-verified-email" as Policy, enabled: true };
type Form = typeof EMPTY;
type Editing = Form & { etag: string };

const words = (text: string): string[] => text.split(/\s+/).filter((s) => s.length > 0);

async function signInAgain(): Promise<void> {
  window.location.assign(`/bff/login?returnTo=${encodeURIComponent(window.location.pathname)}&reauthenticate=true`);
}

export function IdentityProvidersScreen({ organizationId, getCsrfToken, canManage, reauthenticate = signInAgain, refreshSession = async () => undefined }: IdentityProvidersScreenProps): ReactNode {
  const client = useMemo(
    () => createFederationClient({ getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff((input, init) => globalThis.fetch(input, init)) }),
    [getCsrfToken],
  );
  const [items, setItems] = useState<IdentityProvider[] | null>(null);
  const [next, setNext] = useState<string | null>(null);
  const [failure, setFailure] = useState<Failure | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [form, setForm] = useState<Form>(EMPTY);
  const [creating, setCreating] = useState(false);
  const [editing, setEditing] = useState<Editing | null>(null);
  const [removing, setRemoving] = useState<Editing | null>(null);
  const [busy, setBusy] = useState(false);

  const fail = useCallback((error: unknown, response?: Response): void => {
    const p = parseProblem(error, response?.status ?? 0);
    setFailure({ title: p.title, code: p.originalCode ?? p.code, stale: (response?.status ?? p.status) === 412, ...(p.correlationId !== undefined ? { correlationId: p.correlationId } : {}) });
  }, []);

  const load = useCallback(
    async (cursor?: string): Promise<void> => {
      try {
        const { data, error, response } = await client.GET("/admin/v1/organizations/{organizationId}/identity-providers", {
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

  /** Reads one provider with its version, so that an update cannot overwrite a change made since. */
  async function open(alias: string): Promise<void> {
    setFailure(null);
    setNotice(null);
    try {
      const { data, error, response } = await client.GET("/admin/v1/organizations/{organizationId}/identity-providers/{alias}", { params: { path: { organizationId, alias } } });
      if (data === undefined) {
        fail(error, response);
        return;
      }
      setEditing({
        type: data.type,
        alias: data.alias,
        displayName: data.displayName,
        issuer: data.issuer ?? "",
        clientId: data.clientId,
        clientSecret: "",
        scopes: data.scopes.join(" "),
        policy: data.firstLoginPolicy,
        enabled: data.enabled,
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
    const done = await change(() =>
      client.POST("/admin/v1/organizations/{organizationId}/identity-providers", {
        params: { path: { organizationId }, header: { "Idempotency-Key": key } },
        body: {
          type: form.type,
          alias: form.alias.trim(),
          displayName: form.displayName,
          issuer: form.issuer.trim(),
          clientId: form.clientId.trim(),
          clientSecret: form.clientSecret,
          scopes: words(form.scopes),
          firstLoginPolicy: form.policy,
          enabled: form.enabled,
        },
      }),
    );
    if (!done) return;
    setForm(EMPTY);
    setCreating(false);
    setNotice("Provider added.");
    await load();
  }

  async function save(event: FormEvent, current: Editing): Promise<void> {
    event.preventDefault();
    const done = await change(() =>
      client.PATCH("/admin/v1/organizations/{organizationId}/identity-providers/{alias}", {
        params: { path: { organizationId, alias: current.alias }, header: { "If-Match": current.etag } },
        body: {
          alias: current.alias,
          type: current.type,
          displayName: current.displayName,
          clientId: current.clientId.trim(),
          scopes: words(current.scopes),
          firstLoginPolicy: current.policy,
          enabled: current.enabled,
          ...(current.clientSecret === "" ? {} : { clientSecret: current.clientSecret }),
        },
      }),
    );
    if (!done) return;
    await open(current.alias);
    setNotice("Provider saved.");
    await load();
  }

  async function test(alias: string): Promise<void> {
    const done = await change(() => client.POST("/admin/v1/organizations/{organizationId}/identity-providers/{alias}:discover", { params: { path: { organizationId, alias } } }));
    if (done) setNotice("The provider answers and fits this configuration.");
  }

  async function remove(current: Editing): Promise<void> {
    const done = await change(() => client.DELETE("/admin/v1/organizations/{organizationId}/identity-providers/{alias}", { params: { path: { organizationId, alias: current.alias } } }));
    if (!done) return;
    setEditing(null);
    setNotice("Provider removed.");
    await load();
  }

  const listed = !creating && editing === null;
  const list = () => {
    setCreating(false);
    setEditing(null);
  };
  const callback = (alias: string): string => `${window.location.origin}/auth/federation/${alias}/callback`;

  const shared = <T extends Form>(value: T, set: (value: T) => void) => (
    <>
      <label>
        Name on the sign-in button
        <input value={value.displayName} onChange={(e) => set({ ...value, displayName: e.target.value })} required maxLength={100} />
      </label>
      <label>
        Client ID
        <input value={value.clientId} onChange={(e) => set({ ...value, clientId: e.target.value })} required autoComplete="off" />
      </label>
      <label>
        Scopes (separated by spaces)
        <input value={value.scopes} onChange={(e) => set({ ...value, scopes: e.target.value })} required />
      </label>
      <label>
        Who may sign in with it
        <select value={value.policy} onChange={(e) => set({ ...value, policy: e.target.value as Policy })}>
          {Object.entries(POLICIES).map(([id, label]) => (
            <option key={id} value={id}>
              {label}
            </option>
          ))}
        </select>
      </label>
      <label>
        <input type="checkbox" checked={value.enabled} onChange={(e) => set({ ...value, enabled: e.target.checked })} />
        Offer it on the sign-in page
      </label>
    </>
  );

  return (
    <section aria-labelledby="idps-heading">
      {listed ? (
        <PageHeader
          id="idps-heading"
          title="Identity providers"
          description="Let people sign in with an account they already have elsewhere. Two-step verification here still applies."
          actions={
            canManage && (
              <button type="button" className="primary" onClick={() => setCreating(true)}>
                New provider
              </button>
            )
          }
        />
      ) : (
        <PageHeader id="idps-heading" title={editing === null ? "New provider" : editing.displayName} back={{ label: "Identity providers", onClick: list }} />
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
            <button type="button" onClick={() => void open(editing.alias)}>
              Reload provider
            </button>
          )}
        </div>
      )}
      {notice !== null && <p role="status">{notice}</p>}
      {items === null && failure === null && <p aria-busy="true">Loading…</p>}
      {listed && items !== null && items.length === 0 && <p className="empty">No identity providers yet. People sign in with their password.</p>}
      {listed && items !== null && items.length > 0 && (
        <table>
          <caption className="sr-only">Identity providers of this organization</caption>
          <thead>
            <tr>
              <th scope="col">Name</th>
              <th scope="col">Alias</th>
              <th scope="col">Type</th>
              <th scope="col">Status</th>
              {canManage && <th scope="col">Actions</th>}
            </tr>
          </thead>
          <tbody>
            {items.map((p) => (
              <tr key={p.alias}>
                <td>{p.displayName}</td>
                <td>
                  <code>{p.alias}</code>
                </td>
                <td>{KINDS[p.type].label}</td>
                <td>
                  <StatusBadge status={p.enabled ? "Active" : "Disabled"} />
                </td>
                {canManage && (
                  <td>
                    <button type="button" aria-label={`Manage ${p.displayName}`} onClick={() => void open(p.alias)}>
                      Manage
                    </button>
                  </td>
                )}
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
      {creating && (
        <form aria-label="New provider" onSubmit={(e) => void create(e)}>
          <label>
            Type
            <select
              value={form.type}
              onChange={(e) => {
                const type = e.target.value as Kind;
                setForm({ ...form, type, issuer: KINDS[type].issuer, displayName: type === "oidc" ? "" : KINDS[type].label });
              }}
            >
              {Object.entries(KINDS).map(([id, kind]) => (
                <option key={id} value={id}>
                  {kind.label}
                </option>
              ))}
            </select>
          </label>
          <label>
            Alias (in the callback address; cannot be changed)
            <input value={form.alias} onChange={(e) => setForm({ ...form, alias: e.target.value })} required maxLength={63} placeholder="google" />
          </label>
          {form.alias.trim() !== "" && (
            <p>
              Register this redirect address at the provider: <code>{callback(form.alias.trim())}</code>
            </p>
          )}
          <label>
            Issuer (cannot be changed)
            <input type="url" value={form.issuer} onChange={(e) => setForm({ ...form, issuer: e.target.value })} required />
          </label>
          {shared(form, setForm)}
          <label>
            Client secret
            <input type="password" value={form.clientSecret} onChange={(e) => setForm({ ...form, clientSecret: e.target.value })} required autoComplete="new-password" />
          </label>
          <button type="submit" disabled={busy}>
            Add provider
          </button>
          <button type="button" onClick={list}>
            Cancel
          </button>
        </form>
      )}
      {editing !== null && (
        <>
          <div className="card">
            <p>
              Alias <code>{editing.alias}</code>, issuer <code>{editing.issuer}</code> (cannot be changed)
            </p>
            <p>
              Redirect address registered at the provider: <code>{callback(editing.alias)}</code>
            </p>
            <button type="button" disabled={busy} onClick={() => void test(editing.alias)}>
              Test connection
            </button>
          </div>
          <form aria-label={`Settings of ${editing.displayName}`} onSubmit={(e) => void save(e, editing)}>
            {shared(editing, setEditing)}
            <label>
              New client secret (leave empty to keep the stored one)
              <input type="password" value={editing.clientSecret} onChange={(e) => setEditing({ ...editing, clientSecret: e.target.value })} autoComplete="new-password" />
            </label>
            <button type="submit" disabled={busy}>
              Save provider
            </button>
            <button type="button" disabled={busy} onClick={() => setRemoving(editing)}>
              Remove provider
            </button>
          </form>
          <ProviderMappers key={editing.alias} client={client} organizationId={organizationId} alias={editing.alias} canManage={canManage} busy={busy} change={change} saved={() => setNotice("Mappers saved.")} />
        </>
      )}
      {removing !== null && (
        <ConfirmDialog
          open
          onOpenChange={(open) => {
            if (!open) setRemoving(null);
          }}
          title={`Remove ${removing.displayName}?`}
          body="Nobody can sign in with it any more, every link to it is removed, and its client secret is destroyed. People without a password lose their way in until they reset one."
          confirmationText={removing.alias}
          confirmLabel="Remove"
          onConfirm={() => {
            void remove(removing);
          }}
        />
      )}
    </section>
  );
}
