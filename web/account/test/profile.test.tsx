// FR-ACC-001: the profile screen shows the person's own profile, saves name, language and time zone with the antiforgery token,
// never offers the username or the email address for editing, and says what went wrong. Tag: FR=FR-ACC-001
import { cleanup, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ProfileScreen } from "../src/ProfileScreen.js";

let assign: ReturnType<typeof vi.fn>;

beforeEach(() => {
  assign = vi.fn();
  Object.defineProperty(window, "location", { configurable: true, value: { assign, pathname: "/account/", hash: "#profile", origin: "http://localhost:3000" } });
});

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

type Fetch = (input: RequestInfo | URL, init?: RequestInit) => Promise<Response>;
const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { "content-type": status >= 400 ? "application/problem+json" : "application/json" } });
const ada = { username: "ada", displayName: "Ada", locale: "en", timezone: "Europe/London", email: "ada@example.com", emailVerified: false };

describe("Profile screen [FR=FR-ACC-001]", () => {
  it("shows the profile, with the username and email as text and only name, language and time zone as fields", async () => {
    vi.stubGlobal("fetch", vi.fn<Fetch>().mockResolvedValueOnce(json(ada)));
    render(<ProfileScreen getCsrfToken={() => "csrf-1"} />);

    expect(await screen.findByText("ada@example.com (not verified)")).toBeTruthy();
    expect(screen.getByText("ada")).toBeTruthy();
    expect(screen.getAllByRole("textbox")).toHaveLength(3);
    expect((screen.getByLabelText("Name") as HTMLInputElement).value).toBe("Ada");
  });

  it("saves the three fields with the antiforgery token and shows the saved profile", async () => {
    const fetchMock = vi.fn<Fetch>().mockResolvedValueOnce(json(ada)).mockResolvedValueOnce(json({ ...ada, displayName: "Ada L", timezone: "Europe/Berlin" }));
    vi.stubGlobal("fetch", fetchMock);
    render(<ProfileScreen getCsrfToken={() => "csrf-1"} />);
    const user = userEvent.setup();

    const name = await screen.findByLabelText("Name");
    await user.clear(name);
    await user.type(name, "Ada L");
    const zone = screen.getByLabelText(/Time zone/);
    await user.clear(zone);
    await user.type(zone, "Europe/Berlin");
    await user.click(screen.getByRole("button", { name: "Save" }));

    await screen.findByText("Your profile was saved.");
    const request = fetchMock.mock.calls[1]![0] as Request;
    expect(request.method).toBe("PATCH");
    expect(request.url).toBe("http://localhost:3000/account/bff/api/profile");
    expect(request.headers.get("X-CSRF-Token")).toBe("csrf-1");
    expect(await request.clone().json()).toEqual({ displayName: "Ada L", locale: "en", timezone: "Europe/Berlin" });
  });

  it("says a time zone that does not exist is not accepted, and signs in again when the session is gone", async () => {
    vi.stubGlobal("fetch", vi.fn<Fetch>().mockResolvedValueOnce(json(ada)).mockResolvedValueOnce(json({ status: 422, code: "user.timezone_invalid" }, 422)));
    render(<ProfileScreen getCsrfToken={() => "csrf-1"} />);
    const user = userEvent.setup();
    await user.click(await screen.findByRole("button", { name: "Save" }));
    expect((await screen.findByRole("alert")).textContent).toContain("time zone");
    cleanup();

    vi.stubGlobal("fetch", vi.fn<Fetch>().mockResolvedValue(json({ status: 401, code: "auth.unauthenticated" }, 401)));
    render(<ProfileScreen getCsrfToken={() => "csrf-1"} />);
    await vi.waitFor(() => expect(assign).toHaveBeenCalled());
  });
});
