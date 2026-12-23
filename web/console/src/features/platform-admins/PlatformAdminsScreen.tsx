// Platform administrators (FR-CON-004, spec 002): list, invite, resend an invitation, change a role, disable. A change names the version listed (If-Match), so it is refused
// when someone else changed the record meanwhile.
import { createAdminPlatformClient, type CsrfProvider } from "@synvro/shared/api";
import { parseProblem } from "@synvro/shared/problem-details";
import { retryOnceOnCsrfInvalid, runWithStepUp, type OperationResult } from "@synvro/shared/step-up";
import { useCallback, useEffect, useMemo, useState, type FormEvent, type ReactNode } from "react";
import { rewriteToBff } from "../../lib/adminClient.js";
import { ConfirmDialog } from "../../ui/ConfirmDialog.js";
import { PageHeader } from "../../ui/PageHeader.js";
import { StatusBadge } from "../../ui/StatusBadge.js";

export interface PlatformAdminsScreenProps {
  getCsrfToken: CsrfProvider;
  canManage: boolean;
  reauthenticate?: () => Promise<void>;
  refreshSession?: () => Promise<void>;
}

const ROLES = ["platform-admin", "platform-owner", "platform-security", "platform-auditor"] as const;
type Admin = { id: string; userRef: string; role: string; status: string; name: string; version: number };
type Change = { admin: Admin; role?: (typeof ROLES)[number]; status?: "Disabled" };

async function signInAgain(): Promise<void> {
  window.location.assign(`/bff/login?returnTo=${encodeURIComponent(window.location.pathname)}&reauthenticate=true`);
}

export function PlatformAdminsScreen({ getCsrfToken, canManage, reauthenticate = signInAgain, refreshSession = async () => undefined }: PlatformAdminsScreenProps): ReactNode {
  const clients = useMemo(() => {
    const options = { getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff((input, init) => globalThis.fetch(input, init)) };
    return { platform: createAdminPlatformClient(options) };
  }, [getCsrfToken]);
  const [admins, setAdmins] = useState<Admin[] | null>(null);
  const [failure, setFailure] = useState<{ title: string; correlationId?: string } | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [email, setEmail] = useState("");
  const [role, setRole] = useState<(typeof ROLES)[number]>("platform-admin");
  const [confirming, setConfirming] = useState(false);
  const [busy, setBusy] = useState(false);
  const [inviting, setInviting] = useState(false);
  const [changing, setChanging] = useState<Change | null>(null);

  const fail = (error: unknown, status: number): void => {
    const p = parseProblem(error, status);
    setFailure({ title: p.title, ...(p.correlationId !== undefined ? { correlationId: p.correlationId } : {}) });
  };

  const load = useCallback(async (): Promise<void> => {
    try {
      const { data, error, response } = await clients.platform.GET("/admin/v1/platform/admins", { params: { query: { limit: 100 } } });
      if (data === undefined) {
        fail(error, response.status);
        return;
      }
      setAdmins(data.items.map((a) => ({ id: a.id, userRef: a.userRef, role: a.role, status: a.status, version: a.version, name: a.email ?? a.userRef })));
    } catch {
      fail(null, 0);
    }
  }, [clients]);

  useEffect(() => {
    void load();
  }, [load]);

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

  async function invite(): Promise<void> {
    const key = crypto.randomUUID();
    const body = { email, role };
    const done = await change(() => clients.platform.POST("/admin/v1/platform/admins", { params: { header: { "Idempotency-Key": key } }, body }), `Invitation for ${email} requested.`);
    if (done) {
      setEmail("");
      setInviting(false);
    }
  }

  async function apply({ admin, role: newRole, status }: Change): Promise<void> {
    await change(
      () =>
        clients.platform.PATCH("/admin/v1/platform/admins/{adminId}", {
          params: { path: { adminId: admin.id }, header: { "If-Match": `"${admin.version}"` } },
          body: status === undefined ? { ...(newRole === undefined ? {} : { role: newRole }) } : { status },
        }),
      status === undefined ? `Role of ${admin.name} changed.` : `${admin.name} disabled.`,
    );
  }

  function submit(event: FormEvent): void {
    event.preventDefault();
    setConfirming(true);
  }

  return (
    <section aria-labelledby="platform-admins-heading">
      {inviting ? (
        <PageHeader id="platform-admins-heading" title="Invite an administrator" back={{ label: "Platform administrators", onClick: () => setInviting(false) }} />
      ) : (
        <PageHeader
          id="platform-admins-heading"
          title="Platform administrators"
          description="The people who run the platform and its organizations."
          actions={
            canManage &&
            admins !== null && (
              <button type="button" className="primary" onClick={() => setInviting(true)}>
                New administrator
              </button>
            )
          }
        />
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
      {admins === null && failure === null && <p aria-busy="true">Loading…</p>}
      {!inviting && admins !== null && (
        <table>
          <caption className="sr-only">People who administer the platform</caption>
          <thead>
            <tr>
              <th scope="col">Email</th>
              <th scope="col">Role</th>
              <th scope="col">Status</th>
              <th scope="col">Actions</th>
            </tr>
          </thead>
          <tbody>
            {admins.map((a) => (
              <tr key={a.id}>
                <td>{a.name}</td>
                <td>
                  {canManage && a.status !== "Disabled" ? (
                    <select aria-label={`Role of ${a.name}`} value={a.role} disabled={busy} onChange={(e) => setChanging({ admin: a, role: e.target.value as (typeof ROLES)[number] })}>
                      {ROLES.map((r) => (
                        <option key={r} value={r}>
                          {r}
                        </option>
                      ))}
                    </select>
                  ) : (
                    a.role
                  )}
                </td>
                <td>
                  <StatusBadge status={a.status} />
                </td>
                <td>
                  {canManage && a.status === "Invited" && (
                    <button
                      type="button"
                      disabled={busy}
                      aria-label={`Resend invitation to ${a.name}`}
                      onClick={() => void change(() => clients.platform.POST("/admin/v1/platform/admins/{adminId}/invitation:resend", { params: { path: { adminId: a.id } } }), "Invitation sent again.")}
                    >
                      Resend invitation
                    </button>
                  )}
                  {canManage && a.status !== "Disabled" && (
                    <button type="button" disabled={busy} aria-label={`Disable ${a.name}`} onClick={() => setChanging({ admin: a, status: "Disabled" })}>
                      Disable
                    </button>
                  )}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
      {inviting && (
        <form onSubmit={submit}>
          <label>
            Email
            <input type="email" value={email} onChange={(e) => setEmail(e.target.value)} required autoComplete="off" />
          </label>
          <label>
            Role
            <select value={role} onChange={(e) => setRole(e.target.value as typeof role)}>
              {ROLES.map((r) => (
                <option key={r} value={r}>
                  {r}
                </option>
              ))}
            </select>
          </label>
          <button type="submit" disabled={busy}>
            Invite administrator
          </button>
        </form>
      )}
      {changing !== null && (
        <ConfirmDialog
          open
          onOpenChange={(open) => {
            if (!open) setChanging(null);
          }}
          title={changing.status === undefined ? `Make ${changing.admin.name} ${changing.role}?` : `Disable ${changing.admin.name}?`}
          body={changing.status === undefined ? "What they may do on the platform changes at once." : "They lose platform administration. This cannot be undone here."}
          confirmationText={changing.admin.name}
          confirmLabel={changing.status === undefined ? "Change role" : "Disable"}
          onConfirm={() => {
            void apply(changing);
          }}
        />
      )}
      {confirming && (
        <ConfirmDialog
          open
          onOpenChange={(open) => {
            if (!open) setConfirming(false);
          }}
          title={`Invite ${email} as ${role}?`}
          body="This person will be able to administer the whole platform. Check the address."
          confirmationText={email}
          confirmLabel="Invite"
          onConfirm={() => {
            void invite();
          }}
        />
      )}
    </section>
  );
}
