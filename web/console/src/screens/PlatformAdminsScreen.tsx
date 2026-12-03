// Platform administrators (FR-CON-004, spec 002): list, invite, resend an invitation. The admin record carries only the user's id, so the name is read from the Platform
// Organization's users. Changing a role or disabling is not offered: the server requires If-Match and no response gives the version.
import { createAdminPlatformClient, createAdminUsersClient, type CsrfProvider } from "@synvro/shared/api";
import { parseProblem } from "@synvro/shared/problem-details";
import { retryOnceOnCsrfInvalid, runWithStepUp, type OperationResult } from "@synvro/shared/step-up";
import { useCallback, useEffect, useMemo, useState, type FormEvent, type ReactNode } from "react";
import { rewriteToBff } from "../adminClient.js";
import { ConfirmDialog } from "../components/ConfirmDialog.js";

export interface PlatformAdminsScreenProps {
  /** The Platform Organization, from the session. */
  organizationId: string;
  getCsrfToken: CsrfProvider;
  canManage: boolean;
  reauthenticate?: () => Promise<void>;
  refreshSession?: () => Promise<void>;
}

const ROLES = ["platform-admin", "platform-owner", "platform-security", "platform-auditor"] as const;
type Admin = { id: string; userRef: string; role: string; status: string; name: string };

async function signInAgain(): Promise<void> {
  window.location.assign(`/bff/login?returnTo=${encodeURIComponent(window.location.pathname)}&reauthenticate=true`);
}

export function PlatformAdminsScreen({ organizationId, getCsrfToken, canManage, reauthenticate = signInAgain, refreshSession = async () => undefined }: PlatformAdminsScreenProps): ReactNode {
  const clients = useMemo(() => {
    const options = { getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff((input, init) => globalThis.fetch(input, init)) };
    return { platform: createAdminPlatformClient(options), users: createAdminUsersClient(options) };
  }, [getCsrfToken]);
  const [admins, setAdmins] = useState<Admin[] | null>(null);
  const [failure, setFailure] = useState<{ title: string; correlationId?: string } | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [email, setEmail] = useState("");
  const [role, setRole] = useState<(typeof ROLES)[number]>("platform-admin");
  const [confirming, setConfirming] = useState(false);
  const [busy, setBusy] = useState(false);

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
      setAdmins(
        await Promise.all(
          data.items.map(async (a) => {
            const user = await clients.users.GET("/admin/v1/organizations/{organizationId}/users/{userId}", { params: { path: { organizationId, userId: a.userRef } } });
            return { id: a.id, userRef: a.userRef, role: a.role, status: a.status, name: user.data?.username ?? a.userRef };
          }),
        ),
      );
    } catch {
      fail(null, 0);
    }
  }, [clients, organizationId]);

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
    if (done) setEmail("");
  }

  function submit(event: FormEvent): void {
    event.preventDefault();
    setConfirming(true);
  }

  return (
    <section aria-labelledby="platform-admins-heading">
      <h2 id="platform-admins-heading">Platform administrators</h2>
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
      {admins !== null && (
        <table>
          <caption>People who administer the platform</caption>
          <thead>
            <tr>
              <th scope="col">Username</th>
              <th scope="col">Role</th>
              <th scope="col">Status</th>
              <th scope="col">Actions</th>
            </tr>
          </thead>
          <tbody>
            {admins.map((a) => (
              <tr key={a.id}>
                <td>{a.name}</td>
                <td>{a.role}</td>
                <td>{a.status}</td>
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
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
      {canManage && admins !== null && (
        <form onSubmit={submit}>
          <h3>Invite an administrator</h3>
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
