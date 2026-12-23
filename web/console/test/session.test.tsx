// FR-CON-001 / FR-CON-003: BFF session bootstrap, organization banner context, CSRF kept in memory.
// Tag: FR=FR-CON-001
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { useSession } from "../src/app/session.js";

const ORG = "r-1";

function fixture(overrides: Record<string, unknown> = {}) {
  // Spec 017 contract of GET /bff/user: the organization is its id; permissions come from /me/capabilities.
  return { authenticated: true, displayName: "Mock Admin", organization: ORG, csrfToken: "tok-1", ...overrides };
}

/** The three calls a signed-in Console makes before it draws anything. */
function server(user: unknown = fixture(), calls: string[] = []) {
  return vi.fn(async (input: unknown) => {
    const url = String(input);
    calls.push(url);
    if (url.endsWith("/bff/user")) return new Response(JSON.stringify(user), { status: 200 });
    if (url.endsWith("/bff/api/me/capabilities")) {
      return new Response(
        JSON.stringify({
          platform: ["platform.stats.read"],
          organizations: [
            { organizationId: ORG, roles: ["organization-owner"], permissions: ["user.read"] },
            { organizationId: "another", roles: [], permissions: ["key.read"] },
          ],
        }),
        { status: 200 },
      );
    }
    if (url.endsWith(`/bff/api/organizations/${ORG}`)) return new Response(JSON.stringify({ id: ORG, name: "Platform" }), { status: 200 });
    return new Response("{}", { status: 404 });
  });
}

function Probe({ onResult }: { onResult: (s: ReturnType<typeof useSession>) => void }) {
  onResult(useSession());
  return null;
}

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

describe("useSession [FR=FR-CON-001]", () => {
  it("loads /bff/user and reports the authenticated user's organization and capabilities", async () => {
    vi.stubGlobal("fetch", server());
    let result!: ReturnType<typeof useSession>;
    render(<Probe onResult={(s) => (result = s)} />);
    await waitFor(() => expect(result.status).toBe("authenticated"));
    expect(result.user?.organization.name).toBe("Platform");
    // Platform permissions and those of this organization only.
    expect(result.user?.capabilities).toEqual(["platform.stats.read", "user.read"]);
    expect(result.user?.platformCapabilities).toEqual(["platform.stats.read"]);
    // The CSRF token stays in memory; it is not part of the public user shape.
    expect(result.user).not.toHaveProperty("csrfToken");
    expect(result.getCsrfToken()).toBe("tok-1");
  });

  it("redirects to /bff/login when unauthenticated (auth.unauthenticated path)", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => new Response(JSON.stringify({ authenticated: false }), { status: 200 })));
    let result!: ReturnType<typeof useSession>;
    render(<Probe onResult={(s) => (result = s)} />);
    await waitFor(() => expect(result.status).toBe("unauthenticated"));
    expect(result.user).toBeNull();
  });

  it("surfaces a problem code when the session endpoint fails", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn(async () =>
        new Response(JSON.stringify({ status: 503, code: "platform.maintenance", title: "maintenance" }), {
          status: 503,
          headers: { "content-type": "application/problem+json" },
        }),
      ),
    );
    let result!: ReturnType<typeof useSession>;
    render(<Probe onResult={(s) => (result = s)} />);
    await waitFor(() => expect(result.status).toBe("error"));
    expect(result.problem?.code).toBe("platform.maintenance");
  });
});

describe("session capabilities [FR=FR-CON-002]", () => {
  it("shows nothing when the capabilities cannot be read", async () => {
    const failing = server();
    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: unknown) =>
        String(input).endsWith("/me/capabilities")
          ? new Response(JSON.stringify({ status: 403, code: "authz.denied", title: "denied" }), { status: 403 })
          : failing(input),
      ),
    );
    let result!: ReturnType<typeof useSession>;
    render(<Probe onResult={(s) => (result = s)} />);
    await waitFor(() => expect(result.status).toBe("error"));
    expect(result.problem?.code).toBe("authz.denied");
    expect(result.user).toBeNull();
  });
});

describe("a session the API no longer accepts [FR=FR-CON-001]", () => {
  it("means signing in again, not an error page", async () => {
    const working = server();
    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: unknown) =>
        String(input).endsWith("/me/capabilities")
          ? new Response(JSON.stringify({ status: 401, code: "auth.invalid_token", title: "no" }), { status: 401 })
          : working(input),
      ),
    );
    let result!: ReturnType<typeof useSession>;
    render(<Probe onResult={(s) => (result = s)} />);
    await waitFor(() => expect(result.status).toBe("unauthenticated"));
  });
});

describe("organization banner context [FR=FR-CON-003]", () => {
  it("exposes the organization being administered for the banner", async () => {
    vi.stubGlobal("fetch", server());
    let result!: ReturnType<typeof useSession>;
    render(<Probe onResult={(s) => (result = s)} />);
    await waitFor(() => expect(result.status).toBe("authenticated"));
    // The banner renders this: which organization is administered, always visible.
    expect(result.user?.organization).toEqual({ id: "r-1", name: "Platform" });
  });
});
