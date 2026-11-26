// FR-CON-001: the Console holds no tokens. GET /bff/user (spec 017 contract) returns the display name, the id of the
// organization and a CSRF token, which is kept in memory only (never in browser storage, never logged). The
// organization's name and the caller's permissions come from the admin API through the BFF (FR-CON-002).
import { parseProblem, type Problem } from "@synvro/shared/problem-details";
import { useEffect, useRef, useState } from "react";

export interface BffUser {
  authenticated: boolean;
  displayName: string;
  organization: { id: string; name: string };
  capabilities: string[];
  /** What the caller may do as a platform caller; empty for anyone administering a tenant. */
  platformCapabilities: string[];
}

interface BffUserResponse {
  authenticated: boolean;
  displayName?: string;
  organization?: string;
  csrfToken?: string;
}

interface CapabilitiesResponse {
  platform: string[];
  organizations: { organizationId: string; permissions: string[] }[];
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

class RequestFailed extends Error {
  constructor(readonly problem: Problem) {
    super(problem.title);
  }
}

async function getJson<T>(url: string): Promise<T> {
  const res = await fetch(url, { credentials: "same-origin" });
  if (!res.ok) {
    throw new RequestFailed(parseProblem(await res.json().catch(() => null), res.status, res.headers.get("retry-after") ?? undefined));
  }
  return (await res.json()) as T;
}

export function useSession(): Session {
  const [state, setState] = useState<SessionState>({ status: "loading" });
  const csrfRef = useRef<string | null>(null);

  const fetchUser = async (): Promise<void> => {
    try {
      const body = await getJson<BffUserResponse>("/bff/user");
      if (!body.authenticated || body.organization === undefined) {
        setState({ status: "unauthenticated" });
        return;
      }
      csrfRef.current = body.csrfToken ?? null;
      const [capabilities, organization] = await Promise.all([
        getJson<CapabilitiesResponse>("/bff/api/me/capabilities"),
        getJson<{ name: string }>(`/bff/api/organizations/${encodeURIComponent(body.organization)}`),
      ]);
      const own = capabilities.organizations.find((o) => o.organizationId === body.organization)?.permissions ?? [];
      setState({
        status: "authenticated",
        user: {
          authenticated: true,
          displayName: body.displayName ?? "",
          organization: { id: body.organization, name: organization.name },
          capabilities: [...new Set([...capabilities.platform, ...own])].sort(),
          platformCapabilities: [...capabilities.platform].sort(),
        },
      });
    } catch (failure) {
      if (failure instanceof RequestFailed) {
        // A session that ended between the calls means signing in again, not an error page.
        setState(failure.problem.code === "auth.unauthenticated" ? { status: "unauthenticated" } : { status: "error", problem: failure.problem });
        return;
      }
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

/** Redirect the browser to BFF login preserving the current location. `reauthenticate` asks for a new authentication (step-up). */
export function redirectToLogin(reauthenticate = false): void {
  window.location.assign(`/bff/login?returnTo=${encodeURIComponent(window.location.pathname)}${reauthenticate ? "&reauthenticate=true" : ""}`);
}
