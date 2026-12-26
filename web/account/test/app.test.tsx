// FR-ACC-001, FR-ACC-002: the shell renders the section navigation once the BFF session loads, and sends an
// unauthenticated browser to the BFF's sign-in. Tag: FR=FR-ACC-001
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { App } from "../src/App.js";

function fixture() {
  return { authenticated: true, displayName: "Jane Doe", organization: "r-1", csrfToken: "tok-1" };
}

function fakeLocation(hash = ""): { assign: ReturnType<typeof vi.fn> } {
  const assign = vi.fn();
  Object.defineProperty(window, "location", {
    configurable: true,
    value: { assign, pathname: "/account/", hash, origin: "http://localhost:3000" },
  });
  return { assign };
}

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

describe("Account shell [FR=FR-ACC-001]", () => {
  it("asks /account/bff/user and renders the section navigation with its labels", async () => {
    fakeLocation();
    const fetchMock = vi.fn(async (_input: RequestInfo | URL) => new Response(JSON.stringify(fixture()), { status: 200 }));
    vi.stubGlobal("fetch", fetchMock);
    render(<App />);
    const nav = await screen.findByRole("navigation", { name: /account sections/i });
    expect(nav.textContent).toContain("Profile");
    expect(nav.textContent).toContain("Delete account");
    expect(screen.getByText(/signed in as jane doe/i)).toBeTruthy();
    expect(screen.getByRole("link", { name: /sign out/i }).getAttribute("href")).toBe("/account/bff/logout");
    expect(String(fetchMock.mock.calls[0]![0])).toBe("/account/bff/user");
  });

  it("shows the devices screen for its section", async () => {
    fakeLocation("#devices");
    vi.stubGlobal("fetch", vi.fn(async () => new Response(JSON.stringify(fixture()), { status: 200 })));
    render(<App />);
    await screen.findByRole("navigation");
    expect(await screen.findByRole("heading", { name: "Your devices" })).toBeTruthy();
  });

  it("redirects to the BFF's sign-in, returning to where it was, when unauthenticated", async () => {
    const { assign } = fakeLocation("#password");
    vi.stubGlobal("fetch", vi.fn(async () => new Response(JSON.stringify({ authenticated: false }), { status: 200 })));
    render(<App />);
    await waitFor(() => expect(screen.getByText(/redirecting to sign-in/i)).toBeTruthy());
    expect(assign).toHaveBeenCalledWith("/account/bff/login?returnTo=" + encodeURIComponent("/account/#password"));
  });
});
