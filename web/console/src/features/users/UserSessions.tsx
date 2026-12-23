// A user's sessions (FR-SES-003): the live ones, newest first; end one or all of them (`session.read`, `session.revoke`). The server stores no device or address, so none is shown.
import { createSessionsClient } from "@synvro/shared/api";
import { useEffect, useMemo, useState, type ReactNode } from "react";
import { rewriteToBff } from "../../lib/adminClient.js";
import { ConfirmDialog } from "../../ui/ConfirmDialog.js";
import { useUserApi, type UserActionContext } from "./UserActions.js";

interface Session {
  id: string;
  createdAt: string;
  lastSeenAt: string;
}

const when = (value: string): string => `${value.slice(0, 10)} ${value.slice(11, 16)} UTC`;

export function UserSessions({ userId, username, ...context }: UserActionContext & { userId: string; username: string }): ReactNode {
  const { organizationId, capabilities, getCsrfToken } = context;
  const { send, setNotice, busy, messages } = useUserApi(context);
  const client = useMemo(
    () => createSessionsClient({ getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff((input, init) => globalThis.fetch(input, init)) }),
    [getCsrfToken],
  );
  const [sessions, setSessions] = useState<Session[] | null>(null);
  const [next, setNext] = useState<string | null>(null);
  const [reload, setReload] = useState(0);
  // The session to end, or "all".
  const [pending, setPending] = useState<Session | "all" | null>(null);
  const canRevoke = capabilities.includes("session.revoke");
  const path = { organizationId, userId };

  async function load(cursor: string | null): Promise<{ items: Session[]; nextCursor: string | null } | null> {
    const { data, response } = await client.GET("/admin/v1/organizations/{organizationId}/users/{userId}/sessions", {
      params: { path, query: { limit: 50, ...(cursor === null ? {} : { cursor }) } },
    });
    return response.ok && data !== undefined ? { items: data.items, nextCursor: data.nextCursor ?? null } : null;
  }

  const [unread, setUnread] = useState(false);
  useEffect(() => {
    let cancelled = false;
    void load(null)
      .catch(() => null)
      .then((page) => {
        if (cancelled) return;
        setUnread(page === null);
        setSessions(page?.items ?? null);
        setNext(page?.nextCursor ?? null);
      });
    return () => {
      cancelled = true;
    };
    // `load` is new on every render; the list belongs to the user shown.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [client, organizationId, userId, reload]);

  async function more(): Promise<void> {
    const page = await load(next).catch(() => null);
    if (page === null) {
      setUnread(true);
      return;
    }
    setSessions((held) => [...(held ?? []), ...page.items]);
    setNext(page.nextCursor);
  }

  async function end(target: Session | "all"): Promise<void> {
    const done = await send<unknown>(() =>
      target === "all"
        ? client.POST("/admin/v1/organizations/{organizationId}/users/{userId}/sessions:revoke-all", { params: { path } })
        : client.DELETE("/admin/v1/organizations/{organizationId}/users/{userId}/sessions/{sessionId}", { params: { path: { ...path, sessionId: target.id } } }),
    );
    if (done === null) return;
    setNotice(target === "all" ? "All sessions ended." : "Session ended.");
    setReload((r) => r + 1);
  }

  const label = pending === "all" ? "End all sessions" : "End session";

  return (
    <>
      {messages}
      {unread && <p role="alert">The sessions could not be read.</p>}
      {sessions !== null && (
        <>
          <table>
            <caption>Sessions of {username}</caption>
            <thead>
              <tr>
                <th scope="col">Started</th>
                <th scope="col">Last used</th>
                {canRevoke && <th scope="col">Actions</th>}
              </tr>
            </thead>
            <tbody>
              {sessions.map((s) => (
                <tr key={s.id}>
                  <td>{when(s.createdAt)}</td>
                  <td>{when(s.lastSeenAt)}</td>
                  {canRevoke && (
                    <td>
                      <button type="button" disabled={busy} aria-label={`End session started ${when(s.createdAt)}`} onClick={() => setPending(s)}>
                        End
                      </button>
                    </td>
                  )}
                </tr>
              ))}
            </tbody>
          </table>
          {sessions.length === 0 && <p>No live sessions.</p>}
          <p>
            {next !== null && (
              <button type="button" onClick={() => void more()}>
                More sessions
              </button>
            )}
            {canRevoke && (
              // Offered also with an empty list: refresh tokens can outlive the sessions shown.
              <button type="button" disabled={busy} onClick={() => setPending("all")}>
                End all sessions
              </button>
            )}
          </p>
        </>
      )}
      {pending !== null && (
        <ConfirmDialog
          open
          onOpenChange={(open) => {
            if (!open) setPending(null);
          }}
          title={`${label}: ${username}?`}
          body={pending === "all" ? "They are signed out everywhere and applications lose their tokens. They can sign in again." : "That browser is signed out and its applications lose their tokens."}
          confirmationText={username}
          confirmLabel={label}
          onConfirm={() => {
            void end(pending);
          }}
        />
      )}
    </>
  );
}
