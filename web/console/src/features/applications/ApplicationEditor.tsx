// Editing one application (FR-CON-004, spec 008). Each part has its own endpoint; the server validates every address.
import { createAdminApplicationsClient, type CsrfProvider } from "@synvro/shared/api";
import { parseProblem } from "@synvro/shared/problem-details";
import { retryOnceOnCsrfInvalid, runWithStepUp, type OperationResult } from "@synvro/shared/step-up";
import { useEffect, useMemo, useState, type FormEvent, type ReactNode } from "react";
import { rewriteToBff } from "../../lib/adminClient.js";
import { Tabs } from "../../ui/Tabs.js";
import { ConfirmDialog } from "../../ui/ConfirmDialog.js";

export interface ApplicationEditorProps {
  organizationId: string;
  appId: string;
  canAssign?: boolean;
  canRotate?: boolean;
  /** A new secret, to be shown once by the screen. */
  onSecret?: (value: string) => void;
  getCsrfToken: CsrfProvider;
  saved: () => void;
  reauthenticate?: () => Promise<void>;
  refreshSession?: () => Promise<void>;
}

/** An empty field is inherited. */
const minutes = (value: string): number | null => (value === "" ? null : Number(value));

const lines = (value: string): string[] => value.split(/\s+/).filter((v) => v.length > 0);

async function signInAgain(): Promise<void> {
  window.location.assign(`/bff/login?returnTo=${encodeURIComponent(window.location.pathname)}&reauthenticate=true`);
}

export function ApplicationEditor({ canAssign = false, canRotate = false, onSecret = () => undefined, organizationId, appId, getCsrfToken, saved, reauthenticate = signInAgain, refreshSession = async () => undefined }: ApplicationEditorProps): ReactNode {
  const client = useMemo(
    () => createAdminApplicationsClient({ getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff((input, init) => globalThis.fetch(input, init)) }),
    [getCsrfToken],
  );
  const [form, setForm] = useState<{ name: string; scopes: string; firstParty: boolean; consentMode: string; type: string; requirePkce: boolean; signingAlg: string; redirects: string; postLogout: string; origins: string; backchannel: string; sessionRequired: boolean; mfa: boolean; assignment: boolean; access: string; idToken: string; refresh: string } | null>(null);
  const [etag, setEtag] = useState("");
  const [failure, setFailure] = useState<{ title: string; correlationId?: string } | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const params = { path: { organizationId, appId } };
  const [publicKey, setPublicKey] = useState("");
  const [jwksUri, setJwksUri] = useState("");
  const [credentials, setCredentials] = useState<{ id: string; kind: string; state: string; createdAt: string; expiresAt?: string | null }[]>([]);
  const [revoking, setRevoking] = useState<string | null>(null);
  const loadCredentials = async (): Promise<void> => {
    const { data } = await client.GET("/admin/v1/organizations/{organizationId}/applications/{appId}/credentials", { params });
    setCredentials(data ?? []);
  };

  async function rotateCredential(credentialId: string): Promise<void> {
    let secret: string | undefined;
    const done = await send(async () => {
      const answer = await client.POST("/admin/v1/organizations/{organizationId}/applications/{appId}/credentials/{credentialId}:rotate", { params: { path: { organizationId, appId, credentialId } } });
      secret = answer.data?.secret;
      return answer;
    }, "Credential rotated.");
    if (done === null) return;
    if (secret !== undefined) onSecret(secret);
    await loadCredentials();
  }

  async function revokeCredential(credentialId: string): Promise<void> {
    const done = await send(
      () => client.POST("/admin/v1/organizations/{organizationId}/applications/{appId}/credentials/{credentialId}:revoke", { params: { path: { organizationId, appId, credentialId } } }),
      "Credential revoked.",
    );
    if (done !== null) await loadCredentials();
  }

  async function registerKey() {
    let jwk: unknown;
    try {
      jwk = JSON.parse(publicKey);
    } catch {
      setNotice(null);
      setFailure({ title: "That is not a JSON Web Key." });
      return;
    }
    const done = await send(() => client.POST("/admin/v1/organizations/{organizationId}/applications/{appId}/keys", { params, body: { jwk: jwk as Record<string, unknown> } }), "Key added.");
    if (done !== null) {
      setPublicKey("");
      await loadCredentials();
    }
  }

  async function saveJwksUri() {
    const value = jwksUri.trim();
    await send(() => client.PUT("/admin/v1/organizations/{organizationId}/applications/{appId}/jwks-uri", { params, body: { jwksUri: value === "" ? null : value } }), value === "" ? "Key address removed." : "Key address saved.");
  }

  const fail = (error: unknown, status: number): void => {
    const p = parseProblem(error, status);
    setFailure({ title: p.title, ...(p.correlationId !== undefined ? { correlationId: p.correlationId } : {}) });
  };

  useEffect(() => {
    void (async () => {
      try {
        const { data, error, response } = await client.GET("/admin/v1/organizations/{organizationId}/applications/{appId}", { params: { path: { organizationId, appId } } });
        if (data === undefined) return fail(error, response.status);
        setEtag(response.headers.get("etag") ?? "");
        setJwksUri(data.jwksUri ?? "");
        setForm({
          name: data.name,
          scopes: data.allowedScopes.join(" "),
          firstParty: data.firstParty,
          consentMode: data.consentMode,
          type: data.type,
          requirePkce: data.requirePkce,
          signingAlg: data.idTokenSigningAlg,
          redirects: data.redirectUris.join("\n"),
          postLogout: data.postLogoutUris.join("\n"),
          origins: data.allowedOrigins.join("\n"),
          backchannel: data.backchannelLogoutUri ?? "",
          sessionRequired: data.backchannelLogoutSessionRequired,
          mfa: data.mfaRequired,
          assignment: data.assignmentRequired,
          access: String(data.tokenLifetimes?.accessTokenMinutes ?? ""),
          idToken: String(data.tokenLifetimes?.idTokenMinutes ?? ""),
          refresh: String(data.tokenLifetimes?.refreshTokenMinutes ?? ""),
        });
        await loadCredentials();
      } catch {
        fail(null, 0);
      }
    })();
  }, [client, organizationId, appId]);

  async function send(call: () => Promise<{ error?: unknown; response: Response }>, done: string): Promise<Response | null> {
    setFailure(null);
    setNotice(null);
    try {
      const operation = async (): Promise<OperationResult<Response>> => {
        const { error, response } = await call();
        return response.ok ? { ok: true, value: response } : { ok: false, response, error };
      };
      const result = await runWithStepUp(() => retryOnceOnCsrfInvalid(operation, refreshSession), reauthenticate);
      if (result.ok) {
        // Any change moves the application's version, so the next save of the details needs the new one.
        const fresh = await client.GET("/admin/v1/organizations/{organizationId}/applications/{appId}", { params });
        setEtag(fresh.response.headers.get("etag") ?? etag);
        setNotice(done);
        saved();
        return result.value;
      }
      fail(result.error, result.response.status);
    } catch {
      fail(null, 0);
    }
    return null;
  }

  const submit = (action: () => void) => (event: FormEvent) => {
    event.preventDefault();
    action();
  };

  const alert = failure !== null && (
    <div role="alert">
      <p>{failure.title}</p>
      {failure.correlationId !== undefined && (
        <p>
          Error reference: <code>{failure.correlationId}</code>
        </p>
      )}
    </div>
  );
  if (form === null) return alert || <p aria-busy="true">Loading…</p>;
  const set = (change: Partial<NonNullable<typeof form>>) => setForm({ ...form, ...change });
  type Consent = "implicit" | "required" | "explicit-every-time";

  return (
    <>
      {alert}
      {notice !== null && <p role="status">{notice}</p>}
      <Tabs
        label="Application"
        tabs={[
          {
            id: "general",
            label: "General",
            content: (
              <div className="card">
                <form
                  onSubmit={submit(
                    () =>
                      void send(
                        () =>
                          client.PATCH("/admin/v1/organizations/{organizationId}/applications/{appId}", {
                            params: { ...params, header: { "If-Match": etag } },
                            body: { name: form.name, scopes: lines(form.scopes), firstParty: form.firstParty, consentMode: form.consentMode as Consent, idTokenSigningAlg: form.signingAlg as "ES256" | "RS256", ...(form.type === "web" ? { requirePkce: form.requirePkce } : {}) },
                          }),
                        "Details saved.",
                      ),
                  )}
                >
                  <label>
                    Application name
                    <input value={form.name} required maxLength={100} onChange={(e) => set({ name: e.target.value })} />
                  </label>
                  <label>
                    Allowed scopes
                    <input value={form.scopes} onChange={(e) => set({ scopes: e.target.value })} />
                  </label>
                  <label>
                    Consent
                    <select value={form.consentMode} onChange={(e) => set({ consentMode: e.target.value })}>
                      <option value="implicit">implicit</option>
                      <option value="required">required</option>
                      <option value="explicit-every-time">explicit-every-time</option>
                    </select>
                  </label>
                  <label>
                    <input type="checkbox" checked={form.firstParty} onChange={(e) => set({ firstParty: e.target.checked })} />
                    Our own application
                  </label>
                  <label>
                    ID token signature
                    <select value={form.signingAlg} onChange={(e) => set({ signingAlg: e.target.value })}>
                      <option value="ES256">ES256</option>
                      <option value="RS256">RS256, for clients that cannot read ES256</option>
                    </select>
                  </label>
                  {form.type === "web" && (
                    <label>
                      <input type="checkbox" checked={form.requirePkce} onChange={(e) => set({ requirePkce: e.target.checked })} />
                      Require PKCE (switch off only for a server application that cannot send it)
                    </label>
                  )}
                  <button type="submit">Save details</button>
                </form>
              </div>
            ),
          },
          {
            id: "access",
            label: "Access",
            content: (
              <div className="card">
                <label>
                  <input
                    type="checkbox"
                    checked={form.mfa}
                    onChange={(e) => {
                      const required = e.target.checked;
                      void send(() => client.PUT("/admin/v1/organizations/{organizationId}/applications/{appId}/mfa-policy", { params, body: { required } }), "MFA requirement saved.").then((r) => r && set({ mfa: required }));
                    }}
                  />
                  Require multi-factor authentication
                </label>
                <label>
                  <input
                    type="checkbox"
                    checked={form.assignment}
                    disabled={!canAssign}
                    onChange={(e) => {
                      const required = e.target.checked;
                      void send(() => client.PUT("/admin/v1/organizations/{organizationId}/applications/{appId}/assignment-policy", { params, body: { required } }), "Assignment requirement saved.").then((r) => r && set({ assignment: required }));
                    }}
                  />
                  Only members of its assigned groups may sign in (assign groups on the Groups screen)
                </label>
                <form
                  onSubmit={submit(
                    () =>
                      void send(
                        () =>
                          client.PUT("/admin/v1/organizations/{organizationId}/applications/{appId}/token-policy", {
                            params,
                            body: { accessTokenMinutes: minutes(form.access), idTokenMinutes: minutes(form.idToken), refreshTokenMinutes: minutes(form.refresh) },
                          }),
                        "Token lifetimes saved.",
                      ),
                  )}
                >
                  <label>
                    Access token lifetime (minutes, 1 to 10)
                    <input type="number" min={1} max={10} value={form.access} onChange={(e) => set({ access: e.target.value })} />
                  </label>
                  <label>
                    ID token lifetime (minutes, 1 to 10)
                    <input type="number" min={1} max={10} value={form.idToken} onChange={(e) => set({ idToken: e.target.value })} />
                  </label>
                  <label>
                    Refresh token lifetime (minutes, 60 to 43200)
                    <input type="number" min={60} max={43200} value={form.refresh} onChange={(e) => set({ refresh: e.target.value })} />
                  </label>
                  <p className="help">Empty: the organization's lifetime. An application can only be shorter than its organization.</p>
                  <button type="submit">Save token lifetimes</button>
                </form>
              </div>
            ),
          },
          {
            id: "urls",
            label: "URLs",
            content: (
              <div className="card">
                <form onSubmit={submit(() => void send(() => client.PUT("/admin/v1/organizations/{organizationId}/applications/{appId}/redirect-uris", { params, body: { values: lines(form.redirects) } }), "Redirect URIs saved."))}>
                  <label>
                    Redirect URIs, one per line
                    <textarea rows={3} value={form.redirects} onChange={(e) => set({ redirects: e.target.value })} />
                  </label>
                  <button type="submit">Save redirect URIs</button>
                </form>
                <form onSubmit={submit(() => void send(() => client.PUT("/admin/v1/organizations/{organizationId}/applications/{appId}/post-logout-uris", { params, body: { values: lines(form.postLogout) } }), "Post-logout URIs saved."))}>
                  <label>
                    Post-logout URIs, one per line
                    <textarea rows={3} value={form.postLogout} onChange={(e) => set({ postLogout: e.target.value })} />
                  </label>
                  <button type="submit">Save post-logout URIs</button>
                </form>
                <form onSubmit={submit(() => void send(() => client.PUT("/admin/v1/organizations/{organizationId}/applications/{appId}/origins", { params, body: { values: lines(form.origins) } }), "Allowed origins saved."))}>
                  <label>
                    Allowed origins (CORS), one per line
                    <textarea rows={3} value={form.origins} placeholder="https://app.example.com" onChange={(e) => set({ origins: e.target.value })} />
                  </label>
                  <p className="help">
                    Browser applications on these origins may call discovery, keys, token, userinfo and revocation. Write each as scheme, host and port only, with no path or wildcard. The list is shared by every active application of this organization.
                  </p>
                  <button type="submit">Save allowed origins</button>
                </form>
              </div>
            ),
          },
          {
            id: "signout",
            label: "Sign-out",
            content: (
              <div className="card">
                <form
                  onSubmit={submit(
                    () =>
                      void send(
                        () => client.PUT("/admin/v1/organizations/{organizationId}/applications/{appId}/backchannel-logout", { params, body: { uri: form.backchannel || null, sessionRequired: form.sessionRequired } }),
                        "Back-channel sign-out saved.",
                      ),
                  )}
                >
                  <label>
                    Back-channel sign-out URL (empty to remove)
                    <input type="url" value={form.backchannel} onChange={(e) => set({ backchannel: e.target.value })} />
                  </label>
                  <label>
                    <input type="checkbox" checked={form.sessionRequired} onChange={(e) => set({ sessionRequired: e.target.checked })} />
                    The application needs the session id
                  </label>
                  <button type="submit">Save back-channel sign-out</button>
                </form>
              </div>
            ),
          },
          ...(credentials.length > 0 || (canRotate && ["web", "m2m", "service", "api"].includes(form.type))
            ? [
                {
                  id: "credentials",
                  label: "Credentials",
                  content: (
                    <section className="card" aria-label="Credentials">
                      {credentials.length > 0 && (
                        <>
                          <ul>
                            {credentials.map((c) => {
                              const when = c.createdAt.slice(0, 10);
                              return (
                                <li key={c.id}>
                                  {c.kind}, {c.state}, created {when}
                                  {c.expiresAt ? `, ends ${c.expiresAt.slice(0, 10)}` : ""}{" "}
                                  {canRotate && c.kind === "secret" && c.state === "Active" && (
                                    <button type="button" aria-label={`Rotate credential created ${when}`} onClick={() => void rotateCredential(c.id)}>
                                      Rotate
                                    </button>
                                  )}
                                  {canRotate && (c.state === "Active" || c.state === "Expiring") && (
                                    <button type="button" aria-label={`Revoke credential created ${when}`} onClick={() => setRevoking(c.id)}>
                                      Revoke
                                    </button>
                                  )}
                                </li>
                              );
                            })}
                          </ul>
                        </>
                      )}
                      {canRotate && (
                        <form onSubmit={submit(() => void registerKey())}>
                          <label>
                            Public key (JWK), for a client that signs in with a key instead of a secret
                            <textarea rows={4} value={publicKey} placeholder='{"kty":"EC","crv":"P-256","x":"…","y":"…"}' onChange={(e) => setPublicKey(e.target.value)} />
                          </label>
                          <p className="help">Paste only the public key. RSA of 2048 bits or more, or P-256. To replace a key, add the new one, move the application to it, then revoke the old one.</p>
                          <button type="submit" disabled={publicKey.trim() === ""}>
                            Add key
                          </button>
                        </form>
                      )}
                      {canRotate && (
                        <form onSubmit={submit(() => void saveJwksUri())}>
                          <label>
                            Key set address (JWKS URI)
                            <input type="url" value={jwksUri} placeholder="https://client.example/jwks" onChange={(e) => setJwksUri(e.target.value)} />
                          </label>
                          <p className="help">Use this when the client publishes its public keys itself. A replaced key is accepted within 5 minutes. Leave empty and save to remove it.</p>
                          <button type="submit">Save key address</button>
                        </form>
                      )}
                    </section>
                  ),
                },
              ]
            : []),
        ]}
      />
      {revoking !== null && (
        <ConfirmDialog
          open
          onOpenChange={(open) => {
            if (!open) setRevoking(null);
          }}
          title="Revoke this credential?"
          body="It stops working at once. Tokens already issued are not touched."
          confirmationText={form.name}
          confirmLabel="Revoke"
          onConfirm={() => {
            void revokeCredential(revoking);
          }}
        />
      )}
    </>
  );
}
