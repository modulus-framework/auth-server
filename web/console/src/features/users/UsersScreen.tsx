// Users screen (FR-CON-004, M2): organization-scoped list. The organization id comes from the
// session and travels only in the path (/admin/v1/organizations/{organizationId}/users, proxied
// as /bff/api/organizations/{organizationId}/users) — never in a request body.
import { parseProblem } from "@synvro/shared/problem-details";
import { useEffect, useMemo, useState, type ReactNode } from "react";
import { createAdminUsersClient } from "@synvro/shared/api";
import type { CsrfProvider } from "@synvro/shared/api";
import { rewriteToBff } from "../../lib/adminClient.js";
import { PageHeader } from "../../ui/PageHeader.js";
import { StatusBadge } from "../../ui/StatusBadge.js";
import { CreateUserForm, ManageUser, type UserActionContext } from "./UserActions.js";

export interface UsersScreenProps {
  organizationId: string;
  getCsrfToken: CsrfProvider;
  capabilities?: readonly string[];
  /** Re-authentication (step-up); defaults to the BFF login redirect. */
  reauthenticate?: () => Promise<void>;
  refreshSession?: () => Promise<void>;
}

const MANAGE = ["session.read", "user.mfa.reset", "role.assign", "user.invite", "user.update", "user.suspend", "user.activate", "user.deactivate", "user.archive", "user.restore", "user.unlock", "user.require_password_change"];

async function signInAgain(): Promise<void> {
  window.location.assign(`/bff/login?returnTo=${encodeURIComponent(window.location.pathname)}&reauthenticate=true`);
}

interface UserRow {
  id: string;
  username: string;
  status: string;
  email: string;
  displayName: string;
  awaitingApproval?: boolean;
}

interface UsersPage {
  items: UserRow[];
  nextCursor?: string | null;
}

const PAGE_SIZE = 25;

const STATUSES = ["Pending", "Active", "Inactive", "Locked", "Suspended", "Archived", "Deleted"];

export function UsersScreen({ getCsrfToken, organizationId, capabilities = [], reauthenticate = signInAgain, refreshSession = async () => undefined }: UsersScreenProps): ReactNode {
  const [selected, setSelected] = useState<UserRow | null>(null);
  const [version, setVersion] = useState(0);
  const [creating, setCreating] = useState(false);
  const [page, setPage] = useState<UsersPage | null>(null);
  const [cursor, setCursor] = useState<string | null>(null);
  const [cursors, setCursors] = useState<string[]>([]);
  const [typed, setTyped] = useState({ q: "", status: "" });
  const [search, setSearch] = useState({ q: "", status: "" });
  const [problem, setProblem] = useState<{ title: string; correlationId?: string } | null>(null);
  const client = useMemo(
    () => createAdminUsersClient({ getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff(globalThis.fetch.bind(globalThis)) }),
    [getCsrfToken],
  );

  useEffect(() => {
    let cancelled = false;
    void (async () => {
      const res = await client.GET("/admin/v1/organizations/{organizationId}/users", {
        params: {
          path: { organizationId },
          query: { limit: PAGE_SIZE, ...(cursor ? { cursor } : {}), ...(search.q ? { q: search.q } : {}), ...(search.status ? { status: search.status } : {}) },
        },
      });
      if (cancelled) return;
      if (res.error !== undefined) {
        const p = parseProblem(res.error ?? null, res.response.status, res.response.headers.get("retry-after") ?? undefined);
        setProblem({ title: p.title, ...(p.correlationId !== undefined ? { correlationId: p.correlationId } : {}) });
        return;
      }
      setPage((res.data ?? { items: [] }) as UsersPage);
    })();
    return () => {
      cancelled = true;
    };
  }, [client, cursor, organizationId, version, search]);

  if (problem !== null) {
    return (
      <div role="alert">
        <p>{problem.title}</p>
        {problem.correlationId !== undefined && (
          <p>
            Error reference: <code>{problem.correlationId}</code>
          </p>
        )}
      </div>
    );
  }

  if (page === null) {
    return <p aria-busy="true">Loading…</p>;
  }

  const goToNext = () => {
    if (page.nextCursor) {
      setCursors((stack) => [...stack, cursor ?? ""]);
      setCursor(page.nextCursor);
    }
  };
  const goToPrevious = () => {
    const stack = [...cursors];
    const last = stack.pop();
    setCursors(stack);
    setCursor(last === "" || last === undefined ? null : last);
  };

  const context: UserActionContext = { organizationId, getCsrfToken, capabilities, reauthenticate, refreshSession, changed: () => setVersion((v) => v + 1) };
  const canManage = MANAGE.some((p) => capabilities.includes(p));

  if (creating || selected !== null) {
    const list = () => {
      setCreating(false);
      setSelected(null);
    };
    return (
      <section aria-labelledby="users-heading">
        <PageHeader id="users-heading" title={selected === null ? "New user" : selected.username} back={{ label: "Users", onClick: list }} />
        {selected === null ? <CreateUserForm {...context} /> : <ManageUser key={selected.id} {...context} user={selected} />}
      </section>
    );
  }

  return (
    <section aria-labelledby="users-heading">
      <PageHeader
        id="users-heading"
        title="Users"
        description="Everyone who can sign in to this organization."
        actions={
          capabilities.includes("user.create") && (
            <button type="button" className="primary" onClick={() => setCreating(true)}>
              New user
            </button>
          )
        }
      />
      <form
        role="search"
        onSubmit={(e) => {
          e.preventDefault();
          setCursor(null);
          setCursors([]);
          setSearch({ q: typed.q.trim(), status: typed.status });
        }}
      >
        <label>
          Name, username or email begins with
          <input type="search" maxLength={100} value={typed.q} onChange={(e) => setTyped({ ...typed, q: e.target.value })} />
        </label>
        <label>
          Status
          <select value={typed.status} onChange={(e) => setTyped({ ...typed, status: e.target.value })}>
            <option value="">Any</option>
            {STATUSES.map((s) => (
              <option key={s} value={s}>
                {s}
              </option>
            ))}
          </select>
        </label>
        <button type="submit">Search</button>
      </form>
      {page.items.length === 0 ? (
        <p className="empty">{search.q || search.status ? "No users match." : "No users in this organization yet."}</p>
      ) : (
        <table>
          <caption className="sr-only">Users of this organization</caption>
          <thead>
            <tr>
              <th scope="col">Name</th>
              <th scope="col">Username</th>
              <th scope="col">Email</th>
              <th scope="col">Status</th>
              {canManage && <th scope="col">Actions</th>}
            </tr>
          </thead>
          <tbody>
            {page.items.map((u) => (
              <tr key={u.id}>
                <td>{u.displayName}</td>
                <td>{u.username}</td>
                <td>{u.email}</td>
                <td>
                  <StatusBadge status={u.status} />
                  {u.awaitingApproval === true && " awaiting approval"}
                </td>
                {canManage && (
                  <td>
                    <button type="button" aria-label={`Manage ${u.username}`} onClick={() => setSelected(u)}>
                      Manage
                    </button>
                  </td>
                )}
              </tr>
            ))}
          </tbody>
        </table>
      )}
      <nav aria-label="Pagination">
        {cursors.length > 0 && (
          <button type="button" onClick={goToPrevious}>
            Previous
          </button>
        )}
        {page.nextCursor !== null && page.nextCursor !== undefined && (
          <button type="button" onClick={goToNext}>
            Next
          </button>
        )}
      </nav>
    </section>
  );
}
