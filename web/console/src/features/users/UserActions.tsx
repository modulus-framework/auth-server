// Actions on users (FR-CON-004, spec 004): create and invite, edit the name, lifecycle changes with a reason, require a password change, reset MFA.
// What is offered follows the caller's permissions and the state machine; the server decides (FR-CON-002).
import { createAdminRolesClient, createAdminUsersClient, createMfaClient, type CsrfProvider, type Role } from "@synvro/shared/api";
import { parseProblem } from "@synvro/shared/problem-details";
import { retryOnceOnCsrfInvalid, runWithStepUp, type OperationResult } from "@synvro/shared/step-up";
import { useEffect, useMemo, useState, type FormEvent, type ReactNode } from "react";
import { rewriteToBff } from "../../lib/adminClient.js";
import { StatusBadge } from "../../ui/StatusBadge.js";
import { Tabs, type Tab } from "../../ui/Tabs.js";
import { ConfirmDialog } from "../../ui/ConfirmDialog.js";
import { UserLinkedAccounts } from "./UserLinkedAccounts.js";
import { UserSessions } from "./UserSessions.js";

export interface ManagedUser {
  id: string;
  username: string;
  status: string;
  displayName?: string;
  awaitingApproval?: boolean;
}

export interface UserActionContext {
  organizationId: string;
  getCsrfToken: CsrfProvider;
  capabilities: readonly string[];
  reauthenticate: () => Promise<void>;
  refreshSession: () => Promise<void>;
  /** Reload the list after a change. */
  changed: () => void;
}

type Call<T> = () => Promise<{ data?: T; error?: unknown; response: Response }>;
type Failure = { title: string; correlationId?: string };

export function useUserApi({ getCsrfToken, reauthenticate, refreshSession }: UserActionContext) {
  const clients = useMemo(() => {
    const options = { getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff((input, init) => globalThis.fetch(input, init)) };
    return { users: createAdminUsersClient(options), roles: createAdminRolesClient(options), mfa: createMfaClient(options) };
  }, [getCsrfToken]);
  const [failure, setFailure] = useState<Failure | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  /** One request; a new CSRF token or a new sign-in is tried once when the server asks for it. Null means it failed and is shown. */
  async function send<T>(call: Call<T>): Promise<{ data: T | undefined; response: Response } | null> {
    setBusy(true);
    setFailure(null);
    setNotice(null);
    const fail = (error: unknown, status: number): void => {
      const p = parseProblem(error, status);
      setFailure({ title: p.title, ...(p.correlationId !== undefined ? { correlationId: p.correlationId } : {}) });
    };
    try {
      const operation = async (): Promise<OperationResult<{ data: T | undefined; response: Response }>> => {
        const { data, error, response } = await call();
        return response.ok ? { ok: true, value: { data, response } } : { ok: false, response, error };
      };
      const result = await runWithStepUp(() => retryOnceOnCsrfInvalid(operation, refreshSession), reauthenticate);
      if (result.ok) return result.value;
      fail(result.error, result.response.status);
    } catch {
      fail(null, 0);
    } finally {
      setBusy(false);
    }
    return null;
  }

  const messages = (
    <>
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
    </>
  );
  return { ...clients, send, setNotice, busy, messages };
}

export function CreateUserForm(context: UserActionContext): ReactNode {
  const { organizationId, capabilities, changed } = context;
  const { users, send, setNotice, busy, messages } = useUserApi(context);
  const [username, setUsername] = useState("");
  const [email, setEmail] = useState("");
  const [displayName, setDisplayName] = useState("");
  const [invite, setInvite] = useState(true);
  const canInvite = capabilities.includes("user.invite");

  async function create(event: FormEvent): Promise<void> {
    event.preventDefault();
    const key = crypto.randomUUID();
    const created = await send(() =>
      users.POST("/admin/v1/organizations/{organizationId}/users", {
        params: { path: { organizationId }, header: { "Idempotency-Key": key } },
        body: { username, ...(email ? { email } : {}), ...(displayName ? { displayName } : {}) },
      }),
    );
    const id = created?.data?.id;
    if (id === undefined) return;
    const name = username;
    setUsername("");
    setEmail("");
    setDisplayName("");
    changed();
    if (!(canInvite && invite && email !== "")) {
      setNotice(`User ${name} created.`);
      return;
    }
    // A second request: whatever happens to the invitation, the user exists.
    const inviteKey = crypto.randomUUID();
    const sent = await send(() =>
      users.POST("/admin/v1/organizations/{organizationId}/users/{userId}/invitation", {
        params: { path: { organizationId, userId: id }, header: { "Idempotency-Key": inviteKey } },
      }),
    );
    setNotice(
      sent?.data?.notificationQueued === true
        ? `User ${name} created. The invitation is queued for delivery.`
        : `User ${name} created, but no invitation was sent.`,
    );
  }

  return (
    <form onSubmit={(e) => void create(e)}>
      {messages}
      <label>
        Username
        <input value={username} onChange={(e) => setUsername(e.target.value)} required autoComplete="off" />
      </label>
      <label>
        Email
        <input type="email" value={email} onChange={(e) => setEmail(e.target.value)} autoComplete="off" />
      </label>
      <label>
        Display name
        <input value={displayName} onChange={(e) => setDisplayName(e.target.value)} autoComplete="off" />
      </label>
      {canInvite && (
        <label>
          <input type="checkbox" checked={invite} onChange={(e) => setInvite(e.target.checked)} />
          Send an invitation to the email address
        </label>
      )}
      <button type="submit" disabled={busy}>
        Create user
      </button>
    </form>
  );
}

/**
 * The organization roles of one user. `putRoleAssignments` replaces the whole set, so the form appears only once the current set and every role are read, and keeps what is checked.
 */
function UserRoles({ userId, ...context }: UserActionContext & { userId: string }): ReactNode {
  const { organizationId } = context;
  const { roles, send, setNotice, busy, messages } = useUserApi(context);
  const [offered, setOffered] = useState<Role[] | null>(null);
  const [held, setHeld] = useState<string[]>([]);
  const [version, setVersion] = useState("");

  useEffect(() => {
    let cancelled = false;
    void (async () => {
      const current = await send(() => roles.GET("/admin/v1/organizations/{organizationId}/role-assignments", { params: { path: { organizationId }, query: { subjectType: "user", subjectId: userId } } }));
      if (current?.data === undefined) return;
      setVersion(current.response.headers.get("etag") ?? "");
      const all: Role[] = [];
      let cursor: string | undefined;
      do {
        const page = await send(() => roles.GET("/admin/v1/organizations/{organizationId}/roles", { params: { path: { organizationId }, query: { limit: 100, ...(cursor === undefined ? {} : { cursor }) } } }));
        if (page?.data === undefined) return;
        all.push(...page.data.items);
        cursor = page.data.nextCursor ?? undefined;
      } while (cursor !== undefined && !cancelled);
      if (cancelled) return;
      setHeld(current.data.assignments.map((a) => a.roleRef));
      setOffered(all);
    })();
    return () => {
      cancelled = true;
    };
    // `send` is new on every render; the load belongs to the user shown.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [roles, organizationId, userId]);

  async function save(event: FormEvent): Promise<void> {
    event.preventDefault();
    const done = await send(() =>
      roles.PUT("/admin/v1/organizations/{organizationId}/role-assignments", {
        // An empty set names its subject in the address.
        params: { path: { organizationId }, header: { "If-Match": version }, ...(held.length === 0 ? { query: { subjectType: "user" as const, subjectId: userId } } : {}) },
        body: { assignments: [...held].sort().map((roleId) => ({ subjectType: "user" as const, subjectId: userId, roleId })) },
      }),
    );
    if (done !== null) {
      setVersion(done.response.headers.get("etag") ?? version);
      setNotice("Roles saved.");
    }
  }

  return (
    <>
      {messages}
      {offered !== null && (
        <form onSubmit={(e) => void save(e)}>
          <fieldset>
            <legend>Roles</legend>
            {offered.map((r) => (
              <label key={r.id}>
                <input type="checkbox" checked={held.includes(r.id)} onChange={(e) => setHeld(e.target.checked ? [...held, r.id] : held.filter((x) => x !== r.id))} />
                {r.name}
              </label>
            ))}
          </fieldset>
          <button type="submit" disabled={busy || held.length === 0}>
            Save roles
          </button>
        </form>
      )}
    </>
  );
}

type Transition = "suspend" | "activate" | "deactivate" | "unlock" | "archive" | "restore";
type Dangerous = Transition | "require-password-change" | "reset-mfa";

/** docs/architecture/state-machines.md, as the server applies it. */
const ACTIONS: { id: Dangerous; label: string; permission: string; from: (status: string, awaitingApproval: boolean) => boolean; consequence: string }[] = [
  { id: "suspend", label: "Suspend", permission: "user.suspend", from: (s) => s === "Active", consequence: "They cannot sign in and their sessions end." },
  { id: "activate", label: "Activate", permission: "user.activate", from: (s, awaiting) => s === "Suspended" || s === "Inactive" || (s === "Pending" && awaiting), consequence: "They can sign in again." },
  { id: "deactivate", label: "Deactivate", permission: "user.deactivate", from: (s) => s === "Active", consequence: "They cannot sign in and their sessions end." },
  { id: "unlock", label: "Unlock", permission: "user.unlock", from: (s) => s === "Locked", consequence: "The lock after failed sign-ins is lifted." },
  { id: "archive", label: "Archive", permission: "user.archive", from: (s) => s !== "Archived" && s !== "Deleted", consequence: "The account is closed until it is restored." },
  { id: "restore", label: "Restore", permission: "user.restore", from: (s) => s === "Archived", consequence: "The account returns as Inactive." },
  { id: "require-password-change", label: "Require password change", permission: "user.require_password_change", from: (s) => s === "Active", consequence: "They must choose a new password at the next sign-in." },
  { id: "reset-mfa", label: "Reset two-step verification", permission: "user.mfa.reset", from: (s) => s === "Active" || s === "Locked", consequence: "Their authenticator and recovery codes stop working. Check who is asking first." },
];

export function ManageUser({ user, ...context }: UserActionContext & { user: ManagedUser }): ReactNode {
  const { organizationId, capabilities, changed } = context;
  const { users, mfa, send, setNotice, busy, messages } = useUserApi(context);
  const [pending, setPending] = useState<(typeof ACTIONS)[number] | null>(null);
  const [reason, setReason] = useState("");
  const [displayName, setDisplayName] = useState(user.displayName ?? "");
  const [status, setStatus] = useState(user.status);
  const params = { path: { organizationId, userId: user.id } };
  const needsReason = (id: Dangerous): id is Transition => id !== "require-password-change" && id !== "reset-mfa";

  async function run(action: (typeof ACTIONS)[number]): Promise<void> {
    const { id } = action;
    const done = await send<unknown>(() => {
      if (id === "require-password-change") return users.POST("/admin/v1/organizations/{organizationId}/users/{userId}:require-password-change", { params });
      if (id === "reset-mfa") return mfa.POST("/admin/v1/organizations/{organizationId}/users/{userId}/mfa:reset", { params });
      return users.POST(`/admin/v1/organizations/{organizationId}/users/{userId}:${id}`, { params, body: { reason } });
    });
    if (done === null) return;
    // The lifecycle answers name the new status.
    const next = (done.data as { status?: string } | undefined)?.status;
    if (next !== undefined) setStatus(next);
    setNotice(`${action.label}: done.`);
    changed();
  }

  async function rename(event: FormEvent): Promise<void> {
    event.preventDefault();
    const read = await send(() => users.GET("/admin/v1/organizations/{organizationId}/users/{userId}", { params }));
    const etag = read?.response.headers.get("etag");
    if (etag === null || etag === undefined) return;
    const saved = await send(() =>
      users.PATCH("/admin/v1/organizations/{organizationId}/users/{userId}", {
        params: { ...params, header: { "If-Match": etag } },
        body: { displayName },
      }),
    );
    if (saved === null) return;
    setNotice("Name saved.");
    changed();
  }

  async function invitation(method: "send" | "revoke"): Promise<void> {
    const key = crypto.randomUUID();
    const done = await send(() =>
      method === "send"
        ? users.POST("/admin/v1/organizations/{organizationId}/users/{userId}/invitation", { params: { ...params, header: { "Idempotency-Key": key } } })
        : users.DELETE("/admin/v1/organizations/{organizationId}/users/{userId}/invitation", { params }),
    );
    if (done !== null) setNotice(method === "send" ? "Invitation queued for delivery." : "Invitation revoked.");
  }

  const offered = ACTIONS.filter((a) => a.from(status, user.awaitingApproval === true) && capabilities.includes(a.permission));
  const tabs: Tab[] = [];
  if (capabilities.includes("user.update") || offered.length > 0 || (status === "Pending" && capabilities.includes("user.invite"))) {
    tabs.push({
      id: "account",
      label: "Account",
      content: (
        <div className="card">
          {capabilities.includes("user.update") && (
            <form onSubmit={(e) => void rename(e)}>
              <label>
                Display name of {user.username}
                <input value={displayName} onChange={(e) => setDisplayName(e.target.value)} autoComplete="off" />
              </label>
              <button type="submit" disabled={busy}>
                Save name
              </button>
            </form>
          )}
          <div className="toolbar">
            {status === "Pending" && user.awaitingApproval !== true && capabilities.includes("user.invite") && (
              <>
                <button
                  type="button"
                  disabled={busy}
                  onClick={() =>
                    void send(() => users.GET("/admin/v1/organizations/{organizationId}/users/{userId}/invitation", { params })).then((read) => {
                      if (read?.data !== undefined) setNotice(`Invitation ${read.data.status}, expires ${read.data.expiresAt.slice(0, 10)}.`);
                    })
                  }
                >
                  Invitation status
                </button>
                <button type="button" disabled={busy} onClick={() => void invitation("send")}>
                  Send invitation
                </button>
                <button type="button" disabled={busy} onClick={() => void invitation("revoke")}>
                  Revoke invitation
                </button>
              </>
            )}
            {offered.map((a) => (
              <button
                key={a.id}
                type="button"
                disabled={busy}
                onClick={() => {
                  setReason("");
                  setPending(a);
                }}
              >
                {a.label}
              </button>
            ))}
          </div>
        </div>
      ),
    });
  }
  if (capabilities.includes("role.read") && capabilities.includes("role.assign")) {
    tabs.push({ id: "roles", label: "Roles", content: <div className="card"><UserRoles {...context} userId={user.id} /></div> });
  }
  if (capabilities.includes("user.read")) {
    tabs.push({ id: "links", label: "Linked accounts", content: <div className="card"><UserLinkedAccounts {...context} userId={user.id} username={user.username} /></div> });
  }
  if (capabilities.includes("session.read")) {
    tabs.push({ id: "sessions", label: "Sessions", content: <div className="card"><UserSessions {...context} userId={user.id} username={user.username} /></div> });
  }

  return (
    <>
      <p>
        <StatusBadge status={status} />
      </p>
      {messages}
      <Tabs label="User" tabs={tabs} />
      {pending !== null && (
        <ConfirmDialog
          open
          onOpenChange={(open) => {
            if (!open) setPending(null);
          }}
          title={`${pending.label}: ${user.username}?`}
          body={pending.consequence}
          confirmationText={user.username}
          confirmLabel={pending.label}
          {...(needsReason(pending.id) ? { extraField: { label: "Reason", value: reason, onValueChange: setReason, required: true } } : {})}
          onConfirm={() => {
            void run(pending);
          }}
        />
      )}
    </>
  );
}
