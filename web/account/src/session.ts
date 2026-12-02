// FR-ACC-002: the Account Portal holds no tokens. GET /account/bff/user returns the display name, the
// organization id and a CSRF token; the CSRF token is kept in memory only (never in browser storage,
// never logged). On unauthenticated, redirect to /account/bff/login.
import { parseProblem, type Problem } from "@synvro/shared/problem-details";
import { useEffect, useRef, useState } from "react";

export interface BffUser {
  authenticated: boolean;
  displayName: string;
  organization: string;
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
  /** CSRF token from /account/bff/user, memory only. Refetched after login/privilege change. */
  getCsrfToken: () => string | null;
}

export function useSession(): Session {
  const [state, setState] = useState<SessionState>({ status: "loading" });
  const csrfRef = useRef<string | null>(null);

  useEffect(() => {
    let cancelled = false;
    void (async () => {
      try {
        const res = await fetch("/account/bff/user", { credentials: "same-origin" });
        if (!res.ok) {
          const problem = parseProblem(await res.json().catch(() => null), res.status, res.headers.get("retry-after") ?? undefined);
          if (!cancelled) setState({ status: "error", problem });
          return;
        }
        const body = (await res.json()) as BffUserResponse;
        if (!body.authenticated) {
          if (!cancelled) setState({ status: "unauthenticated" });
          return;
        }
        csrfRef.current = body.csrfToken ?? null;
        const { csrfToken: _omit, ...user } = body;
        if (!cancelled) setState({ status: "authenticated", user });
      } catch {
        if (!cancelled) {
          setState({ status: "error", problem: parseProblem(null) });
        }
      }
    })();
    return () => {
      cancelled = true;
    };
  }, []);

  return {
    status: state.status,
    user: state.status === "authenticated" ? state.user : null,
    problem: state.status === "error" ? state.problem : null,
    getCsrfToken: () => csrfRef.current,
  };
}

/**
 * Redirect the browser to the BFF's sign-in, returning to the same place. `reauthenticate` asks the sign-in page for the password
 * (and the second step) again, for an action that needs recent proof.
 */
export function redirectToLogin(reauthenticate = false): void {
  const returnTo = encodeURIComponent(window.location.pathname + window.location.hash);
  window.location.assign(`/account/bff/login?returnTo=${returnTo}${reauthenticate ? "&reauthenticate=true" : ""}`);
}
