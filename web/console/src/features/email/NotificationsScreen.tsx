// Email (FR-CON-004, spec 003): the organization's mail server, its message templates and recent deliveries. The password is only ever a reference to a secret.
// A template or preview is shown as text and never rendered: it is markup somebody typed.
import { createAdminNotificationsClient, type AdminNotificationsPaths, type CsrfProvider } from "@synvro/shared/api";
import { parseProblem } from "@synvro/shared/problem-details";
import { retryOnceOnCsrfInvalid, runWithStepUp, type OperationResult } from "@synvro/shared/step-up";
import { useCallback, useEffect, useMemo, useState, type FormEvent, type ReactNode } from "react";
import { rewriteToBff } from "../../lib/adminClient.js";
import { PageHeader } from "../../ui/PageHeader.js";
import { Tabs } from "../../ui/Tabs.js";

type Paths = AdminNotificationsPaths;
type Settings = Paths["/admin/v1/organizations/{organizationId}/notifications/email"]["get"]["responses"]["200"]["content"]["application/json"];
type Delivery = Paths["/admin/v1/organizations/{organizationId}/notifications/deliveries"]["get"]["responses"]["200"]["content"]["application/json"]["items"][number];
type Preview = Paths["/admin/v1/organizations/{organizationId}/templates/{key}/{locale}:preview"]["post"]["responses"]["200"]["content"]["application/json"];

/** FR-NTF-003; the server has no list. */
const TEMPLATES = ["verification", "reset", "enrollment", "login-alert", "mfa-change", "suspension", "security-alert", "device-request", "account-notice"];
const EMPTY = { host: "", port: "587", security: "starttls", username: "", passwordRef: "", fromAddress: "", fromName: "", enabled: true };

export interface NotificationsScreenProps {
  organizationId: string;
  getCsrfToken: CsrfProvider;
  canSaveSettings: boolean;
  canReadTemplates: boolean;
  canSaveTemplates: boolean;
  canReadDeliveries: boolean;
  reauthenticate?: () => Promise<void>;
  refreshSession?: () => Promise<void>;
}

async function signInAgain(): Promise<void> {
  window.location.assign(`/bff/login?returnTo=${encodeURIComponent(window.location.pathname)}&reauthenticate=true`);
}

export function NotificationsScreen(props: NotificationsScreenProps): ReactNode {
  const { organizationId, getCsrfToken, canSaveSettings, canReadTemplates, canSaveTemplates, canReadDeliveries, reauthenticate = signInAgain, refreshSession = async () => undefined } = props;
  const client = useMemo(
    () => createAdminNotificationsClient({ getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff((input, init) => globalThis.fetch(input, init)) }),
    [getCsrfToken],
  );
  const [form, setForm] = useState<typeof EMPTY | null>(null);
  const [etag, setEtag] = useState<string | null>(null);
  const [key, setKey] = useState(TEMPLATES[0]!);
  const [locale, setLocale] = useState("en");
  const [template, setTemplate] = useState<{ key: string; locale: string; subject: string; bodyHtml: string; bodyText: string; version: number } | null>(null);
  const [preview, setPreview] = useState<Preview | null>(null);
  const [deliveries, setDeliveries] = useState<Delivery[] | null>(null);
  const [failure, setFailure] = useState<{ title: string; correlationId?: string } | null>(null);
  const [notice, setNotice] = useState<string | null>(null);

  const fail = useCallback((error: unknown, status: number): void => {
    const p = parseProblem(error, status);
    setFailure({ title: p.title, ...(p.correlationId !== undefined ? { correlationId: p.correlationId } : {}) });
  }, []);

  const fill = (s: Settings): void =>
    setForm({ host: s.host, port: String(s.port), security: s.security, username: s.username ?? "", passwordRef: s.passwordRef ?? "", fromAddress: s.fromAddress, fromName: s.fromName ?? "", enabled: s.enabled });

  useEffect(() => {
    void (async () => {
      try {
        const { data, error, response } = await client.GET("/admin/v1/organizations/{organizationId}/notifications/email", { params: { path: { organizationId } } });
        if (data !== undefined) {
          fill(data);
          setEtag(response.headers.get("etag"));
        } else if (response.status === 404) {
          setForm(EMPTY);
        } else {
          fail(error, response.status);
        }
        if (canReadDeliveries) {
          const list = await client.GET("/admin/v1/organizations/{organizationId}/notifications/deliveries", { params: { path: { organizationId } } });
          if (list.data !== undefined) setDeliveries(list.data.items);
          else fail(list.error, list.response.status);
        }
      } catch {
        fail(null, 0);
      }
    })();
  }, [client, organizationId, canReadDeliveries, fail]);

  async function send<T>(call: () => Promise<{ data?: T; error?: unknown; response: Response }>): Promise<{ data: T; response: Response } | null> {
    setFailure(null);
    setNotice(null);
    try {
      const operation = async (): Promise<OperationResult<{ data: T; response: Response }>> => {
        const { data, error, response } = await call();
        return data === undefined ? { ok: false, response, error } : { ok: true, value: { data, response } };
      };
      const result = await runWithStepUp(() => retryOnceOnCsrfInvalid(operation, refreshSession), reauthenticate);
      if (result.ok) return result.value;
      fail(result.error, result.response.status);
    } catch {
      fail(null, 0);
    }
    return null;
  }

  async function saveSettings(event: FormEvent): Promise<void> {
    event.preventDefault();
    if (form === null) return;
    const body = {
      host: form.host,
      port: Number(form.port),
      security: form.security as Settings["security"],
      username: form.username || null,
      passwordRef: form.passwordRef || null,
      fromAddress: form.fromAddress,
      fromName: form.fromName || null,
      enabled: form.enabled,
    };
    const saved = await send(() =>
      client.PUT("/admin/v1/organizations/{organizationId}/notifications/email", {
        // The first save has no version to name.
        params: { path: { organizationId }, ...(etag === null ? {} : { header: { "If-Match": etag } }) } as { path: { organizationId: string }; header: { "If-Match": string } },
        body,
      }),
    );
    if (saved === null) return;
    fill(saved.data);
    setEtag(saved.response.headers.get("etag"));
    setNotice("Mail server saved.");
  }

  async function open(): Promise<void> {
    setPreview(null);
    setTemplate(null);
    const read = await send(() => client.GET("/admin/v1/organizations/{organizationId}/templates/{key}/{locale}", { params: { path: { organizationId, key, locale } } }));
    if (read !== null) setTemplate({ key, locale, subject: read.data.subject, bodyHtml: read.data.bodyHtml, bodyText: read.data.bodyText ?? "", version: read.data.version ?? 0 });
  }

  async function templateCall(action: "preview" | "save"): Promise<void> {
    if (template === null) return;
    const params = { path: { organizationId, key: template.key, locale: template.locale } };
    const body = { subject: template.subject, bodyHtml: template.bodyHtml, bodyText: template.bodyText || null };
    if (action === "preview") {
      const done = await send(() => client.POST("/admin/v1/organizations/{organizationId}/templates/{key}/{locale}:preview", { params, body }));
      if (done !== null) setPreview(done.data);
    } else {
      const done = await send(() => client.PUT("/admin/v1/organizations/{organizationId}/templates/{key}/{locale}", { params: { ...params, header: { "If-Match": `"${template.version}"` } }, body }));
      if (done !== null) {
        setTemplate({ ...template, version: done.data.version ?? template.version });
        setNotice("Template saved.");
      }
    }
  }

  const input = (name: Exclude<keyof typeof EMPTY, "enabled" | "security">, label: string, required = false, type = "text") => (
    <label>
      {label}
      <input type={type} required={required} readOnly={!canSaveSettings} value={form?.[name] ?? ""} onChange={(e) => form && setForm({ ...form, [name]: e.target.value })} autoComplete="off" />
    </label>
  );

  return (
    <section aria-labelledby="email-heading">
      <PageHeader id="email-heading" title="Email" description="The mail server this organization sends through, the messages it sends, and what was delivered." />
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
      <Tabs
        label="Email"
        tabs={[
          {
            id: "server",
            label: "Mail server",
            content: (
              <>
                {form !== null && (
                  <form onSubmit={(e) => void saveSettings(e)}>
                                        {input("host", "Server", true)}
                    {input("port", "Port", true, "number")}
                    <label>
                      Security
                      <select value={form.security} disabled={!canSaveSettings} onChange={(e) => setForm({ ...form, security: e.target.value })}>
                        <option value="starttls">starttls</option>
                        <option value="tls">tls</option>
                        <option value="none">none</option>
                      </select>
                    </label>
                    {input("username", "Username")}
                    {input("passwordRef", "Password secret reference (not the password)")}
                    {input("fromAddress", "From address", true, "email")}
                    {input("fromName", "From name")}
                    <label>
                      <input type="checkbox" checked={form.enabled} disabled={!canSaveSettings} onChange={(e) => setForm({ ...form, enabled: e.target.checked })} />
                      Send through this server
                    </label>
                    {canSaveSettings && <button type="submit">Save mail server</button>}
                  </form>
                )}
              </>
            ),
          },
          ...(canReadTemplates
            ? [
                {
                  id: "templates",
                  label: "Templates",
                  content: (
                    <div className="card">
                      {canReadTemplates && (
                        <>
                          <label>
                            Message
                            <select value={key} onChange={(e) => setKey(e.target.value)}>
                              {TEMPLATES.map((t) => (
                                <option key={t} value={t}>
                                  {t}
                                </option>
                              ))}
                            </select>
                          </label>
                          <label>
                            Language
                            <input value={locale} onChange={(e) => setLocale(e.target.value)} />
                          </label>
                          <button type="button" onClick={() => void open()}>
                            Open template
                          </button>
                          {template !== null && (
                            <form
                              onSubmit={(e) => {
                                e.preventDefault();
                                void templateCall("save");
                              }}
                            >
                              <label>
                                Subject
                                <input value={template.subject} readOnly={!canSaveTemplates} onChange={(e) => setTemplate({ ...template, subject: e.target.value })} />
                              </label>
                              <label>
                                HTML body
                                <textarea rows={8} value={template.bodyHtml} readOnly={!canSaveTemplates} onChange={(e) => setTemplate({ ...template, bodyHtml: e.target.value })} />
                              </label>
                              <label>
                                Text body
                                <textarea rows={5} value={template.bodyText} readOnly={!canSaveTemplates} onChange={(e) => setTemplate({ ...template, bodyText: e.target.value })} />
                              </label>
                              <button type="button" onClick={() => void templateCall("preview")}>
                                Preview
                              </button>
                              {canSaveTemplates && <button type="submit">Save template</button>}
                            </form>
                          )}
                          {preview !== null && (
                            <div className="table-scroll" tabIndex={0} role="region" aria-label="Preview">
                              <p>{preview.subject}</p>
                              <pre>{preview.bodyHtml}</pre>
                              <pre>{preview.bodyText}</pre>
                            </div>
                          )}
                        </>
                      )}
                    </div>
                  ),
                },
              ]
            : []),
          {
            id: "deliveries",
            label: "Deliveries",
            content: (
              <>
                {deliveries !== null && (
                  <div className="table-scroll" tabIndex={0} role="region" aria-label="Deliveries">
                    <table>
                      <caption>Recent deliveries (recipients are shown as fingerprints)</caption>
                      <thead>
                        <tr>
                          <th scope="col">Time</th>
                          <th scope="col">Message</th>
                          <th scope="col">Recipient</th>
                          <th scope="col">Status</th>
                          <th scope="col">Attempts</th>
                        </tr>
                      </thead>
                      <tbody>
                        {deliveries.map((d) => (
                          <tr key={d.id}>
                            <td className="nowrap">{d.createdAt?.replace("T", " ").slice(0, 19)}</td>
                            <td>{d.template}</td>
                            <td>
                              <code>{d.recipientFingerprint}</code>
                            </td>
                            <td>{d.status}</td>
                            <td>{d.attempts}</td>
                          </tr>
                        ))}
                      </tbody>
                    </table>
                  </div>
                )}
              </>
            ),
          },
        ]}
      />
    </section>
  );
}
