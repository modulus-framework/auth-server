// FR-CON-002, AS-CON-10: on a tenant's host the platform's screens are neither offered nor reachable by address.
import { cleanup, render, screen } from "@testing-library/react";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, describe, expect, it } from "vitest";
import { App } from "../src/app/App.js";

function signedIn(permissions: string[]) {
  return [
    http.get("*/bff/user", () => HttpResponse.json({ authenticated: true, displayName: "Tia Tenant", organization: "t-1", csrfToken: "tok" })),
    http.get("*/bff/api/me/capabilities", () => HttpResponse.json({ platform: [], organizations: [{ organizationId: "t-1", roles: [], permissions }] })),
    http.get("*/bff/api/organizations/t-1", () => HttpResponse.json({ id: "t-1", name: "Acme" })),
    http.get("*/bff/api/organizations/t-1/users", () => HttpResponse.json({ items: [], nextCursor: null })),
  ];
}

const platformCalls: string[] = [];
const server = setupServer();

beforeAll(() => server.listen());
afterEach(() => {
  cleanup();
  server.resetHandlers();
  server.events.removeAllListeners();
  platformCalls.length = 0;
  window.location.hash = "";
});
afterAll(() => server.close());

function watchPlatformCalls(): void {
  server.events.on("request:start", ({ request }) => {
    const path = new URL(request.url).pathname;
    if (path.endsWith("/bff/api/organizations") || path.includes("/bff/api/platform/")) platformCalls.push(path);
  });
}

describe("tenant console [FR=FR-CON-002] [AS=AS-CON-10]", () => {
  it.each(["", "#dashboard", "#organizations"])("shows the first permitted screen when the address is '%s'", async (hash) => {
    server.use(...signedIn(["organization.read", "user.read"]));
    watchPlatformCalls();
    window.location.hash = hash;

    render(<App />);

    expect(await screen.findByRole("heading", { name: /users/i })).toBeDefined();
    expect(screen.getAllByRole("listitem").map((i) => i.textContent)).toEqual(["Users"]);
    expect(platformCalls).toEqual([]);
  });

  it("says so when the account has no administrative access", async () => {
    server.use(...signedIn([]));
    watchPlatformCalls();

    render(<App />);

    expect(await screen.findByText("This account has no administrative access.")).toBeDefined();
    expect(screen.queryAllByRole("listitem")).toHaveLength(0);
    expect(platformCalls).toEqual([]);
  });
});
