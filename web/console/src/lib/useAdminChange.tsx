// What the units and groups screens share: a change with step-up and CSRF retry, the message it ends with, and the whole of a paged list.
import { parseProblem } from "@synvro/shared/problem-details";
import { retryOnceOnCsrfInvalid, runWithStepUp, type OperationResult } from "@synvro/shared/step-up";
import { useCallback, useState, type ReactNode } from "react";

export interface Answer {
  error?: unknown;
  response: Response;
}

export async function signInAgain(): Promise<void> {
  window.location.assign(`/bff/login?returnTo=${encodeURIComponent(window.location.pathname)}&reauthenticate=true`);
}

/** Follows `nextCursor` to the end; a tree cannot be shown from one page of it. Stops after 20 pages. */
export async function readAll<T>(page: (cursor: string | undefined) => Promise<{ data?: { items: T[]; nextCursor?: string | null }; error?: unknown; response: Response }>): Promise<
  { items: T[] } | { error: unknown; response: Response }
> {
  const items: T[] = [];
  let cursor: string | undefined;
  for (let n = 0; n < 20; n++) {
    const { data, error, response } = await page(cursor);
    if (data === undefined) return { error, response };
    items.push(...data.items);
    cursor = data.nextCursor ?? undefined;
    if (cursor === undefined) break;
  }
  return { items };
}

export function useAdminChange(reauthenticate: () => Promise<void>, refreshSession: () => Promise<void>) {
  const [failure, setFailure] = useState<{ title: string; correlationId?: string } | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const fail = useCallback((error: unknown, status: number): void => {
    const p = parseProblem(error, status);
    setFailure({ title: p.title, ...(p.correlationId !== undefined ? { correlationId: p.correlationId } : {}) });
  }, []);

  const change = useCallback(
    async (call: () => Promise<Answer>, done: string): Promise<boolean> => {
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
        return true;
      } catch {
        fail(null, 0);
        return false;
      } finally {
        setBusy(false);
      }
    },
    [fail, reauthenticate, refreshSession],
  );

  const messages: ReactNode = (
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

  return { change, fail, busy, messages };
}

/** Depth-first order of a tree given as a flat list, siblings by name. */
export function treeOrder<T extends { id: string; name: string; parentId?: string | null }>(items: T[]): { item: T; level: number }[] {
  const ids = new Set(items.map((i) => i.id));
  const out: { item: T; level: number }[] = [];
  const walk = (parent: string | null, level: number): void => {
    items
      .filter((i) => (i.parentId != null && ids.has(i.parentId) ? i.parentId : null) === parent)
      .sort((a, b) => a.name.localeCompare(b.name))
      .forEach((item) => {
        out.push({ item, level });
        walk(item.id, level + 1);
      });
  };
  walk(null, 0);
  return out;
}

/** The ids of a node and of everything below it: a tree node cannot be moved there. */
export function subtree<T extends { id: string; parentId?: string | null }>(items: T[], rootId: string): Set<string> {
  const ids = new Set([rootId]);
  for (let grown = true; grown; ) {
    grown = false;
    for (const i of items) {
      if (!ids.has(i.id) && i.parentId != null && ids.has(i.parentId)) {
        ids.add(i.id);
        grown = true;
      }
    }
  }
  return ids;
}

export interface Person {
  id: string;
  name: string;
}
