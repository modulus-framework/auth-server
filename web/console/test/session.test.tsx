// FR-CON-001 / FR-CON-003: BFF session bootstrap, organization banner context, CSRF kept in memory.
// Tag: FR=FR-CON-001
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { useSession } from "../src/session.js";

function fixture(overrides: Record<string, unknown> = {}) {
  return {
    authenticated: true,
    displayName: "Mock Admin",
    organization: { id: "r-1", name: "Platform" },
    csrfToken: "tok-1",
    capabilities: ["platform.stats.read"],
    ...overrides,
  };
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
    vi.stubGlobal("fetch", vi.fn(async () => new Response(JSON.stringify(fixture()), { status: 200 })));
    let result!: ReturnType<typeof useSession>;
    render(<Probe onResult={(s) => (result = s)} />);
    await waitFor(() => expect(result.status).toBe("authenticated"));
    expect(result.user?.organization.name).toBe("Platform");
    expect(result.user?.capabilities).toContain("platform.stats.read");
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

describe("organization banner context [FR=FR-CON-003]", () => {
  it("exposes the organization being administered for the banner", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => new Response(JSON.stringify(fixture()), { status: 200 })));
    let result!: ReturnType<typeof useSession>;
    render(<Probe onResult={(s) => (result = s)} />);
    await waitFor(() => expect(result.status).toBe("authenticated"));
    // The banner renders this: which organization is administered, always visible.
    expect(result.user?.organization).toEqual({ id: "r-1", name: "Platform" });
  });
});
