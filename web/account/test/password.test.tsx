// FR-ACC-001, FR-USR-003 (AS-USR-46): the password screen changes the password through /account/bff/api, with the
// antiforgery token, and says what went wrong. Tag: FR=FR-ACC-001
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { PasswordScreen } from "../src/PasswordScreen.js";

let assign: ReturnType<typeof vi.fn>;

beforeEach(() => {
  assign = vi.fn();
  Object.defineProperty(window, "location", {
    configurable: true,
    value: { assign, pathname: "/account/", hash: "#password", origin: "http://localhost:3000" },
  });
});

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

async function fill(current: string, next: string, again: string): Promise<void> {
  const user = userEvent.setup();
  if (current) await user.type(screen.getByLabelText("Current password"), current);
  if (next) await user.type(screen.getByLabelText("New password"), next);
  if (again) await user.type(screen.getByLabelText("Repeat the new password"), again);
  await user.click(screen.getByRole("button", { name: "Change password" }));
}

function problem(status: number, code: string, headers: Record<string, string> = {}): Response {
  return new Response(JSON.stringify({ title: code, status, code, correlationId: "c-123" }), {
    status,
    headers: { "content-type": "application/problem+json", ...headers },
  });
}

describe("Password screen [FR=FR-ACC-001]", () => {
  it("sends the change to the BFF with the antiforgery token, clears the fields and tells the user", async () => {
    const fetchMock = vi.fn(async (_input: RequestInfo | URL, _init?: RequestInit) => new Response(null, { status: 204 }));
    vi.stubGlobal("fetch", fetchMock);
    render(<PasswordScreen getCsrfToken={() => "csrf-1"} />);

    await fill("old-secret-123", "new-secret-456", "new-secret-456");

    await screen.findByText(/your password was changed/i);
    const request = fetchMock.mock.calls[0]![0] as Request;
    expect(request.url).toBe("http://localhost:3000/account/bff/api/password:change");
    expect(request.method).toBe("POST");
    expect(request.headers.get("X-CSRF-Token")).toBe("csrf-1");
    expect(await request.clone().json()).toEqual({ currentPassword: "old-secret-123", newPassword: "new-secret-456" });
    expect((screen.getByLabelText("Current password") as HTMLInputElement).value).toBe("");
    expect((screen.getByLabelText("New password") as HTMLInputElement).value).toBe("");
  });

  it("sends nothing when a field is empty or the two new passwords differ", async () => {
    const fetchMock = vi.fn();
    vi.stubGlobal("fetch", fetchMock);
    render(<PasswordScreen getCsrfToken={() => "csrf-1"} />);

    await fill("old", "new-one", "");
    expect((await screen.findByRole("alert")).textContent).toMatch(/fill in all three/i);
    cleanup();
    render(<PasswordScreen getCsrfToken={() => "csrf-1"} />);
    await fill("old", "new-one", "new-two");
    expect((await screen.findByRole("alert")).textContent).toMatch(/not the same/i);
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it.each([
    ["user.current_password_wrong", 422, /current password is not right/i],
    ["user.password_breached", 422, /data breaches/i],
    ["user.password_reused", 422, /recently/i],
    ["user.password_too_short", 422, /too short/i],
    ["rate_limit.exceeded", 429, /too many requests/i],
  ])("shows the message of %s and the error reference", async (code, status, text) => {
    vi.stubGlobal("fetch", vi.fn(async () => problem(status, code, status === 429 ? { "retry-after": "30" } : {})));
    render(<PasswordScreen getCsrfToken={() => "csrf-1"} />);

    await fill("old", "new-secret-456", "new-secret-456");

    const alert = await screen.findByRole("alert");
    expect(alert.textContent).toMatch(text);
    expect(alert.textContent).toContain("c-123");
    // A refused change keeps what was typed, so the person can correct it; nothing says it was saved.
    expect(screen.queryByText(/your password was changed/i)).toBeNull();
    expect((screen.getByLabelText("New password") as HTMLInputElement).value).toBe("new-secret-456");
  });

  it("offers to sign in again with the second step when the session did not pass it", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => problem(403, "account.second_step_required")));
    render(<PasswordScreen getCsrfToken={() => "csrf-1"} />);

    await fill("old", "new-secret-456", "new-secret-456");
    await userEvent.setup().click(await screen.findByRole("button", { name: "Sign in again" }));

    expect(assign).toHaveBeenCalledWith("/account/bff/login?returnTo=" + encodeURIComponent("/account/#password") + "&reauthenticate=true");
  });

  it("sends the browser to sign in when the session has ended", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => problem(401, "auth.unauthenticated")));
    render(<PasswordScreen getCsrfToken={() => "csrf-1"} />);

    await fill("old", "new-secret-456", "new-secret-456");

    await waitFor(() => expect(assign).toHaveBeenCalledWith("/account/bff/login?returnTo=" + encodeURIComponent("/account/#password")));
  });

  it("never puts a password in the page's text or in an address", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => problem(422, "user.password_breached")));
    render(<PasswordScreen getCsrfToken={() => "csrf-1"} />);

    await fill("old-secret-123", "new-secret-456", "new-secret-456");
    await screen.findByRole("alert");

    expect(document.body.textContent).not.toContain("old-secret-123");
    expect(document.body.textContent).not.toContain("new-secret-456");
    expect(assign).not.toHaveBeenCalled();
  });
});
