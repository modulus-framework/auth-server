// FR-ACC-001: the login-history screen lists the person's own sign-ins and refused attempts, read only, and handles an empty list, a gone session and a failure. Tag: FR=FR-ACC-001
import { cleanup, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { LoginHistoryScreen } from "../src/LoginHistoryScreen.js";

let assign: ReturnType<typeof vi.fn>;

beforeEach(() => {
  assign = vi.fn();
  Object.defineProperty(window, "location", { configurable: true, value: { assign, pathname: "/account/", hash: "#login-history", origin: "http://localhost:3000" } });
});

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { "content-type": status >= 400 ? "application/problem+json" : "application/json" } });

describe("Login history screen [FR=FR-ACC-001]", () => {
  it("lists sign-ins and refused attempts, newest first, with the methods and nothing about an address", async () => {
    const fetchMock = vi.fn(async (_input: RequestInfo | URL, _init?: RequestInit) =>
      json({ items: [{ at: "2026-12-02T10:00:00Z", outcome: "success", methods: ["pwd", "otp"] }, { at: "2026-12-02T09:00:00Z", outcome: "failure", methods: [], failure: "invalid_credentials" }], nextCursor: null }),
    );
    vi.stubGlobal("fetch", fetchMock);
    render(<LoginHistoryScreen getCsrfToken={() => "csrf-1"} />);

    const rows = await screen.findAllByRole("listitem");

    expect(rows).toHaveLength(2);
    expect((fetchMock.mock.calls[0]![0] as Request).url).toMatch(/\/account\/bff\/api\/login-history\??$/);
    expect(within(rows[0]!).getByText("Signed in")).toBeTruthy();
    expect(within(rows[0]!).getByText("Methods: pwd, otp")).toBeTruthy();
    expect(within(rows[1]!).getByText("Refused")).toBeTruthy();
    expect(screen.queryByRole("button")).toBeNull();
  });

  it("says so when there is nothing, signs in again when the session is gone, and shows a failure with its reference", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => json({ items: [], nextCursor: null })));
    render(<LoginHistoryScreen getCsrfToken={() => "csrf-1"} />);
    await screen.findByText("Nothing to show yet.");
    cleanup();

    vi.stubGlobal("fetch", vi.fn(async () => json({ status: 401, code: "auth.unauthenticated" }, 401)));
    render(<LoginHistoryScreen getCsrfToken={() => "csrf-1"} />);
    await waitFor(() => expect(assign).toHaveBeenCalled());
    cleanup();

    vi.stubGlobal("fetch", vi.fn(async () => json({ status: 500, code: "server.error", correlationId: "c-7" }, 500)));
    render(<LoginHistoryScreen getCsrfToken={() => "csrf-1"} />);
    expect((await screen.findByRole("alert")).textContent).toContain("c-7");
  });
});
