// FR-ACC-001, FR-MFA-001, FR-MFA-003: the MFA screen shows whether an authenticator is set up, sets one up with the key shown once,
// shows the recovery codes once, and asks for a new sign-in when the session has not passed the second step. Tag: FR=FR-ACC-001
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { MfaScreen } from "../src/MfaScreen.js";

let assign: ReturnType<typeof vi.fn>;

beforeEach(() => {
  assign = vi.fn();
  Object.defineProperty(window, "location", {
    configurable: true,
    value: { assign, pathname: "/account/", hash: "#mfa", origin: "http://localhost:3000" },
  });
});

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { "content-type": status >= 400 ? "application/problem+json" : "application/json" } });
const status = (totpEnabled: boolean, secondStepPassed: boolean, left = 0) => json({ totpEnabled, recoveryCodesRemaining: left, secondStepPassed });
type Fetch = (input: RequestInfo | URL, init?: RequestInit) => Promise<Response>;

describe("MFA screen [FR=FR-ACC-001]", () => {
  it("sets up an authenticator: the key is shown, the code is sent with the antiforgery token, the recovery codes are shown once", async () => {
    const fetchMock = vi
      .fn<Fetch>()
      .mockResolvedValueOnce(status(false, false))
      .mockResolvedValueOnce(json({ secret: "JBSWY3DPEHPK3PXP", secretUri: "otpauth://totp/Acme:ada?secret=JBSWY3DPEHPK3PXP" }))
      .mockResolvedValueOnce(json({ codes: ["AAAA-BBBB-CCCC-DDDD", "EEEE-FFFF-GGGG-HHHH"], generatedAt: "2026-12-02T10:00:00Z" }))
      .mockResolvedValueOnce(status(true, false, 10));
    vi.stubGlobal("fetch", fetchMock);
    render(<MfaScreen getCsrfToken={() => "csrf-1"} />);
    const user = userEvent.setup();

    await user.click(await screen.findByRole("button", { name: "Set up an authenticator" }));
    expect(await screen.findByText("JBSWY3DPEHPK3PXP")).toBeTruthy();
    expect((fetchMock.mock.calls[1]![0] as Request).url).toBe("http://localhost:3000/account/bff/api/mfa/totp:begin");
    await user.type(screen.getByLabelText("Code"), "123456");
    await user.click(screen.getByRole("button", { name: "Turn on" }));

    expect(await screen.findByText("AAAA-BBBB-CCCC-DDDD")).toBeTruthy();
    const activate = fetchMock.mock.calls[2]![0] as Request;
    expect(activate.url).toBe("http://localhost:3000/account/bff/api/mfa/totp:activate");
    expect(activate.headers.get("X-CSRF-Token")).toBe("csrf-1");
    expect(await activate.clone().json()).toEqual({ code: "123456" });
    expect(screen.queryByText("JBSWY3DPEHPK3PXP")).toBeNull();

    await user.click(screen.getByRole("button", { name: "I have saved them" }));
    expect(screen.queryByText("AAAA-BBBB-CCCC-DDDD")).toBeNull();
    expect(await screen.findByText("An authenticator is set up.")).toBeTruthy();
  });

  it("says a wrong code is wrong and keeps the key on screen", async () => {
    vi.stubGlobal(
      "fetch",
      vi
        .fn<Fetch>()
        .mockResolvedValueOnce(status(false, false))
        .mockResolvedValueOnce(json({ secret: "JBSWY3DPEHPK3PXP", secretUri: "otpauth://totp/x" }))
        .mockResolvedValueOnce(json({ status: 422, code: "mfa.code_invalid" }, 422)),
    );
    render(<MfaScreen getCsrfToken={() => "csrf-1"} />);
    const user = userEvent.setup();

    await user.click(await screen.findByRole("button", { name: "Set up an authenticator" }));
    await user.type(await screen.findByLabelText("Code"), "000000");
    await user.click(screen.getByRole("button", { name: "Turn on" }));

    expect((await screen.findByRole("alert")).textContent).toContain("incorrect or has expired");
    expect(screen.getByText("JBSWY3DPEHPK3PXP")).toBeTruthy();
  });

  it("asks for a new sign-in instead of offering changes when the session has not passed the second step", async () => {
    vi.stubGlobal("fetch", vi.fn<Fetch>().mockResolvedValueOnce(status(true, false, 7)));
    render(<MfaScreen getCsrfToken={() => "csrf-1"} />);

    expect(await screen.findByText("Recovery codes left: 7")).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Remove the authenticator" })).toBeNull();
    expect(screen.queryByRole("button", { name: "Make new recovery codes" })).toBeNull();
    await userEvent.setup().click(screen.getByRole("button", { name: "Sign in again with your authenticator" }));
    expect(assign).toHaveBeenCalled();
  });

  it("removes the authenticator with a code and shows that it is gone", async () => {
    const fetchMock = vi
      .fn<Fetch>()
      .mockResolvedValueOnce(status(true, true, 4))
      .mockResolvedValueOnce(new Response(null, { status: 204 }))
      .mockResolvedValueOnce(status(false, true));
    vi.stubGlobal("fetch", fetchMock);
    render(<MfaScreen getCsrfToken={() => "csrf-1"} />);
    const user = userEvent.setup();

    await user.type(await screen.findByLabelText("Code"), "654321");
    await user.click(screen.getByRole("button", { name: "Remove the authenticator" }));

    await screen.findByText("The authenticator was removed.");
    const request = fetchMock.mock.calls[1]![0] as Request;
    expect(request.method).toBe("DELETE");
    expect(request.headers.get("X-CSRF-Token")).toBe("csrf-1");
    expect(await request.clone().json()).toEqual({ code: "654321" });
    await waitFor(() => expect(screen.getByText("No authenticator is set up.")).toBeTruthy());
  });

  it("sends the person to sign in again when the session is gone", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => json({ status: 401, code: "auth.unauthenticated" }, 401)));
    render(<MfaScreen getCsrfToken={() => "csrf-1"} />);
    await waitFor(() => expect(assign).toHaveBeenCalled());
  });
});
