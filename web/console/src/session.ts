// FR-CON-001: the Console holds no tokens. GET /bff/user returns the display name,
// organization context and a CSRF token; the CSRF token is kept in memory only (never in
// browser storage, never logged). On unauthenticated, redirect to /bff/login.
import { parseProblem, type Problem } from "@synvro/shared/problem-details";
import { useEffect, useRef, useState } from "react";

export interface BffUser {
  authenticated: boolean;
  displayName: string;
  organization: { id: string; name: string };
  capabilities: string[];
}

interface BffUserResponse extends BffUser {
  csrfToken?: string;
}

export type SessionState =
  | { status: "loading" }
  | { status: "unauthenticated" }
  | { status: "error"; problem: Problem }
  | { status: "authenticated"; user: BffUser };

export interface Session {
  status: SessionState["status"];
  user: BffUser | null;
  problem: Problem | null;
  /** CSRF token from /bff/user, memory only. Refetched after login/privilege change. */
  getCsrfToken: () => string | null;
  /** Re-fetch GET /bff/user (e.g. after csrf.invalid) to pick up a new token. */
  refreshSession: () => Promise<void>;
}

export function useSession(): Session {
  const [state, setState] = useState<SessionState>({ status: "loading" });
  const csrfRef = useRef<string | null>(null);

  const fetchUser = async (): Promise<void> => {
    try {
      const res = await fetch("/bff/user", { credentials: "same-origin" });
      if (!res.ok) {
        const problem = parseProblem(await res.json().catch(() => null), res.status, res.headers.get("retry-after") ?? undefined);
        setState({ status: "error", problem });
        return;
      }
      const body = (await res.json()) as BffUserResponse;
      if (!body.authenticated) {
        setState({ status: "unauthenticated" });
        return;
      }
      csrfRef.current = body.csrfToken ?? null;
      const { csrfToken: _omit, ...user } = body;
      setState({ status: "authenticated", user });
    } catch {
      setState({ status: "error", problem: parseProblem(null) });
    }
  };

  useEffect(() => {
    let cancelled = false;
    if (cancelled) return;
    void fetchUser();
  }, []);

  return {
    status: state.status,
    user: state.status === "authenticated" ? state.user : null,
    problem: state.status === "error" ? state.problem : null,
    getCsrfToken: () => csrfRef.current,
    refreshSession: fetchUser,
  };
}

/** Redirect the browser to BFF login preserving the current location. */
export function redirectToLogin(): void {
  window.location.assign(`/bff/login?returnTo=${encodeURIComponent(window.location.pathname)}`);
}
