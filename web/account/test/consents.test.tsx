// FR-ACC-001, FR-CNS-003: the consents screen lists what the person allowed, takes a consent back with the antiforgery token and shows the list again,
// and says what went wrong. Tag: FR=FR-ACC-001
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ConsentsScreen } from "../src/ConsentsScreen.js";

let assign: ReturnType<typeof vi.fn>;

beforeEach(() => {
  assign = vi.fn();
  Object.defineProperty(window, "location", { configurable: true, value: { assign, pathname: "/account/", hash: "#consents", origin: "http://localhost:3000" } });
});

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

type Fetch = (input: RequestInfo | URL, init?: RequestInit) => Promise<Response>;
const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { "content-type": status >= 400 ? "application/problem+json" : "application/json" } });
const consent = { id: "c1", applicationId: "11111111-1111-1111-1111-111111111111", applicationName: "Orders", grantedScopes: ["openid", "profile"], grantedAt: "2026-12-02T08:00:00Z", expiresAt: null };

describe("Consents screen [FR=FR-ACC-001]", () => {
  it("lists what each application may do", async () => {
    vi.stubGlobal("fetch", vi.fn<Fetch>().mockResolvedValueOnce(json({ items: [consent], nextCursor: null })));
    render(<ConsentsScreen getCsrfToken={() => "csrf-1"} />);

    expect(await screen.findByText("Orders")).toBeTruthy();
    expect(screen.getByText("Allowed: openid, profile")).toBeTruthy();
  });

  it("takes a consent back with the antiforgery token and shows the list again", async () => {
    const fetchMock = vi.fn<Fetch>().mockResolvedValueOnce(json({ items: [consent], nextCursor: null })).mockResolvedValueOnce(new Response(null, { status: 204 })).mockResolvedValueOnce(json({ items: [], nextCursor: null }));
    vi.stubGlobal("fetch", fetchMock);
    render(<ConsentsScreen getCsrfToken={() => "csrf-1"} />);

    await userEvent.setup().click(await screen.findByRole("button", { name: "Take back consent" }));

    await screen.findByText("The consent was taken back.");
    const request = fetchMock.mock.calls[1]![0] as Request;
    expect(request.method).toBe("DELETE");
    expect(request.url).toBe("http://localhost:3000/account/bff/api/consents/11111111-1111-1111-1111-111111111111");
    expect(request.headers.get("X-CSRF-Token")).toBe("csrf-1");
    await screen.findByText("No application holds your consent.");
  });

  it("signs in again when the session is gone and shows a failure with its reference", async () => {
    vi.stubGlobal("fetch", vi.fn<Fetch>().mockResolvedValue(json({ status: 401, code: "auth.unauthenticated" }, 401)));
    render(<ConsentsScreen getCsrfToken={() => "csrf-1"} />);
    await waitFor(() => expect(assign).toHaveBeenCalled());
    cleanup();

    vi.stubGlobal("fetch", vi.fn<Fetch>().mockResolvedValue(json({ status: 500, code: "server.error", correlationId: "c-5" }, 500)));
    render(<ConsentsScreen getCsrfToken={() => "csrf-1"} />);
    expect((await screen.findByRole("alert")).textContent).toContain("c-5");
  });
});
