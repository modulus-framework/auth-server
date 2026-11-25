// FR-ACC-001: shell renders section navigation after the BFF session loads.
// Tag: FR=FR-ACC-001
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { App } from "../src/App.js";

function fixture() {
  return {
    authenticated: true,
    displayName: "Jane Doe",
    organization: { id: "r-1", name: "Acme" },
    csrfToken: "tok-1",
    capabilities: [],
  };
}

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

describe("Account shell [FR=FR-ACC-001]", () => {
  it("renders the section navigation once the session is authenticated", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => new Response(JSON.stringify(fixture()), { status: 200 })));
    render(<App />);
    const nav = await screen.findByRole("navigation", { name: /account sections/i });
    expect(nav.textContent).toContain("section.profile");
    expect(nav.textContent).toContain("section.accountDeletion");
  });

  it("redirects to sign-in when unauthenticated", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => new Response(JSON.stringify({ authenticated: false }), { status: 200 })));
    render(<App />);
    await waitFor(() => expect(screen.getByText(/redirecting to sign-in/i)).toBeTruthy());
  });
});
