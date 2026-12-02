// FR-ACC-001, FR-SES-003: the sessions screen lists the person's own sessions through /account/bff/api, marks the current one,
// ends another one or all the others with the antiforgery token, and says what went wrong. Tag: FR=FR-ACC-001
import { cleanup, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { SessionsScreen } from "../src/SessionsScreen.js";

let assign: ReturnType<typeof vi.fn>;

beforeEach(() => {
  assign = vi.fn();
  Object.defineProperty(window, "location", {
    configurable: true,
    value: { assign, pathname: "/account/", hash: "#sessions", origin: "http://localhost:3000" },
  });
});

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

const session = (id: string, current: boolean) => ({
  id,
  createdAt: "2026-12-02T08:00:00Z",
  lastSeenAt: "2026-12-02T09:00:00Z",
  idleExpiresAt: "2026-12-02T10:00:00Z",
  absoluteExpiresAt: "2026-12-02T20:00:00Z",
  status: "Active",
  current,
});

const page = (...items: ReturnType<typeof session>[]) =>
  new Response(JSON.stringify({ items, nextCursor: null }), { status: 200, headers: { "content-type": "application/json" } });

const two = () => page(session("11111111-1111-1111-1111-111111111111", true), session("22222222-2222-2222-2222-222222222222", false));

describe("Sessions screen [FR=FR-ACC-001]", () => {
  it("lists the sessions, marks the current one and offers to end only the others", async () => {
    const fetchMock = vi.fn(async (_input: RequestInfo | URL, _init?: RequestInit) => two());
    vi.stubGlobal("fetch", fetchMock);
    render(<SessionsScreen getCsrfToken={() => "csrf-1"} />);

    const rows = await screen.findAllByRole("listitem");

    expect(rows).toHaveLength(2);
    expect((fetchMock.mock.calls[0]![0] as Request).url).toMatch(/^http:\/\/localhost:3000\/account\/bff\/api\/sessions\??$/);
    expect(within(rows[0]!).getByText("This session")).toBeTruthy();
    expect(within(rows[0]!).queryByRole("button")).toBeNull();
    expect(within(rows[1]!).getByRole("button", { name: "End this session" })).toBeTruthy();
  });

  it("ends one session with the antiforgery token and shows the list again", async () => {
    const fetchMock = vi
      .fn<(input: RequestInfo | URL, init?: RequestInit) => Promise<Response>>()
      .mockResolvedValueOnce(two())
      .mockResolvedValueOnce(new Response(null, { status: 204 }))
      .mockResolvedValueOnce(page(session("11111111-1111-1111-1111-111111111111", true)));
    vi.stubGlobal("fetch", fetchMock);
    render(<SessionsScreen getCsrfToken={() => "csrf-1"} />);
    const user = userEvent.setup();

    await user.click(await screen.findByRole("button", { name: "End this session" }));

    await screen.findByText(/session was ended/i);
    const request = fetchMock.mock.calls[1]![0] as Request;
    expect(request.method).toBe("DELETE");
    expect(request.url).toBe("http://localhost:3000/account/bff/api/sessions/22222222-2222-2222-2222-222222222222");
    expect(request.headers.get("X-CSRF-Token")).toBe("csrf-1");
    await waitFor(() => expect(screen.getAllByRole("listitem")).toHaveLength(1));
  });

  it("ends all the other sessions", async () => {
    const fetchMock = vi
      .fn<(input: RequestInfo | URL, init?: RequestInit) => Promise<Response>>()
      .mockResolvedValueOnce(two())
      .mockResolvedValueOnce(new Response(null, { status: 204 }))
      .mockResolvedValueOnce(page(session("11111111-1111-1111-1111-111111111111", true)));
    vi.stubGlobal("fetch", fetchMock);
    render(<SessionsScreen getCsrfToken={() => "csrf-1"} />);
    const user = userEvent.setup();

    await user.click(await screen.findByRole("button", { name: "Sign out of all other sessions" }));

    await screen.findByText(/other sessions were ended/i);
    const request = fetchMock.mock.calls[1]![0] as Request;
    expect(request.method).toBe("POST");
    expect(request.url).toBe("http://localhost:3000/account/bff/api/sessions:revoke-all");
    expect(request.headers.get("X-CSRF-Token")).toBe("csrf-1");
  });

  it("sends the person to sign in again when the session is gone, and says so when the list cannot be read", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => new Response(JSON.stringify({ status: 401, code: "auth.unauthenticated" }), { status: 401, headers: { "content-type": "application/problem+json" } })));
    render(<SessionsScreen getCsrfToken={() => "csrf-1"} />);
    await waitFor(() => expect(assign).toHaveBeenCalled());
    cleanup();

    vi.stubGlobal("fetch", vi.fn(async () => new Response(JSON.stringify({ status: 500, code: "server.error", correlationId: "c-9" }), { status: 500, headers: { "content-type": "application/problem+json" } })));
    render(<SessionsScreen getCsrfToken={() => "csrf-1"} />);
    expect((await screen.findByRole("alert")).textContent).toContain("c-9");
  });
});
