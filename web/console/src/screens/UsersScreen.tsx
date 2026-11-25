// Users screen (FR-CON-004, M2): organization-scoped list. The organization id comes from the
// session and travels only in the path (/admin/v1/organizations/{organizationId}/users, proxied
// as /bff/api/organizations/{organizationId}/users) — never in a request body.
import { parseProblem } from "@synvro/shared/problem-details";
import { useEffect, useMemo, useState, type ReactNode } from "react";
import { createAdminUsersClient } from "@synvro/shared/api";
import type { CsrfProvider } from "@synvro/shared/api";
import { rewriteToBff } from "../adminClient.js";

interface UserRow {
  id: string;
  username: string;
  status: string;
  email: string;
  displayName: string;
}

interface UsersPage {
  items: UserRow[];
  nextCursor?: string | null;
}

const PAGE_SIZE = 25;

export function UsersScreen({ getCsrfToken, organizationId }: { getCsrfToken: CsrfProvider; organizationId: string }): ReactNode {
  const [page, setPage] = useState<UsersPage | null>(null);
  const [cursor, setCursor] = useState<string | null>(null);
  const [cursors, setCursors] = useState<string[]>([]);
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
          query: { limit: PAGE_SIZE, ...(cursor ? { cursor } : {}) },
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
  }, [client, cursor, organizationId]);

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

  return (
    <section aria-labelledby="users-heading">
      <h2 id="users-heading">Users</h2>
      {page.items.length === 0 ? (
        <p>No users in this organization yet.</p>
      ) : (
        <table>
          <caption>Users of this organization</caption>
          <thead>
            <tr>
              <th scope="col">Name</th>
              <th scope="col">Username</th>
              <th scope="col">Email</th>
              <th scope="col">Status</th>
            </tr>
          </thead>
          <tbody>
            {page.items.map((u) => (
              <tr key={u.id}>
                <td>{u.displayName}</td>
                <td>{u.username}</td>
                <td>{u.email}</td>
                <td>{u.status}</td>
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
