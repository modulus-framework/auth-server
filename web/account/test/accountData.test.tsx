// FR-USR-009, FR-ACC-001 (AS-USR-47, AS-USR-48, AS-USR-49, AS-USR-51): the person deletes their account, or cancels that, and downloads their data, through /account/bff/api.
// Tag: FR=FR-USR-009
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { DataExportScreen } from "../src/DataExportScreen.js";
import { DeletionScreen } from "../src/DeletionScreen.js";

let assign: ReturnType<typeof vi.fn>;

beforeEach(() => {
  assign = vi.fn();
  Object.defineProperty(window, "location", {
    configurable: true,
    value: { assign, pathname: "/account/", hash: "#account-deletion", origin: "http://localhost:3000" },
  });
});

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

function json(status: number, body: unknown): Response {
  return new Response(JSON.stringify(body), { status, headers: { "content-type": status < 400 ? "application/json" : "application/problem+json" } });
}

const problem = (status: number, code: string): Response => json(status, { title: code, status, code, correlationId: "c-123" });
const pending = { requestedAt: "2026-12-14T10:00:00Z", scheduledFor: "2026-12-28T10:00:00Z" };
const nonePending = (): Response => problem(404, "user.deletion_not_requested");

function stub(...answers: (() => Response)[]): Request[] {
  const seen: Request[] = [];
  vi.stubGlobal("fetch", async (input: RequestInfo | URL, init?: RequestInit) => {
    seen.push(input instanceof Request ? input : new Request(input, init));
    return (answers.shift() ?? (() => problem(500, "internal")))();
  });
  return seen;
}

async function ask(password: string, code: string, confirmed: boolean): Promise<void> {
  const user = userEvent.setup();
  if (password) await user.type(await screen.findByLabelText("Current password"), password);
  if (code) await user.type(screen.getByLabelText(/Authenticator or recovery code/), code);
  if (confirmed) await user.click(await screen.findByLabelText(/I understand/));
  await user.click(screen.getByRole("button", { name: "Delete my account" }));
}

describe("Delete account screen [FR=FR-USR-009]", () => {
  it("sends the request with the password, the code and the antiforgery token, then shows the date", async () => {
    const seen = stub(nonePending, () => json(202, pending));
    render(<DeletionScreen getCsrfToken={() => "csrf-1"} />);

    await ask("old-secret-123", "123456", true);

    expect(await screen.findByText(/will be deleted after/)).toHaveProperty("textContent", expect.stringContaining("2026"));
    const post = seen[1]!;
    expect(post.method).toBe("POST");
    expect(post.url).toContain("/account/bff/api/deletion-request");
    expect(post.headers.get("x-csrf-token")).toBe("csrf-1");
    expect(await post.json()).toEqual({ confirm: true, currentPassword: "old-secret-123", code: "123456" });
  });

  it("sends nothing without the confirmation", async () => {
    const seen = stub(nonePending);
    render(<DeletionScreen getCsrfToken={() => "csrf-1"} />);

    await ask("old-secret-123", "", false);

    expect(screen.getByRole("alert").textContent).toContain("Enter your password and tick the box");
    expect(seen).toHaveLength(1);
  });

  it.each([
    [422, "user.current_password_wrong", "current password is not right"],
    [422, "mfa.code_invalid", "code is incorrect"],
    [409, "owner.last_owner", "only owner"],
    [409, "account.platform_admin", "platform administrator"],
  ])("says why a request was refused (%i %s)", async (status, code, text) => {
    stub(nonePending, () => problem(status, code));
    render(<DeletionScreen getCsrfToken={() => "csrf-1"} />);

    await ask("old-secret-123", "", true);

    await waitFor(() => expect(screen.getByRole("alert").textContent).toContain(text));
  });

  it("shows a pending deletion and cancels it", async () => {
    const seen = stub(() => json(200, pending), () => new Response(null, { status: 204 }));
    render(<DeletionScreen getCsrfToken={() => "csrf-1"} />);

    await userEvent.setup().click(await screen.findByRole("button", { name: "Keep my account" }));

    expect(await screen.findByLabelText("Current password")).toBeTruthy();
    expect(seen[1]!.method).toBe("DELETE");
    expect(seen[1]!.headers.get("x-csrf-token")).toBe("csrf-1");
  });
});

describe("Data export screen [FR=FR-USR-009]", () => {
  it("asks for an export and links to its download", async () => {
    const seen = stub(() => json(202, { jobId: "0193f3a0-0000-7000-8000-000000000001", status: "ready" }));
    render(<DataExportScreen getCsrfToken={() => "csrf-1"} />);

    await userEvent.setup().click(screen.getByRole("button", { name: "Prepare my data" }));

    const link = await screen.findByRole("link", { name: /Download my data/ });
    expect(link.getAttribute("href")).toBe("/account/bff/api/data-export/0193f3a0-0000-7000-8000-000000000001");
    expect(link.hasAttribute("download")).toBe(true);
    expect(seen[0]!.url).toContain("/account/bff/api/data-export");
  });

  it("says when there were too many requests", async () => {
    stub(() => problem(429, "rate_limit.exceeded"));
    render(<DataExportScreen getCsrfToken={() => "csrf-1"} />);

    await userEvent.setup().click(screen.getByRole("button", { name: "Prepare my data" }));

    await waitFor(() => expect(screen.getByRole("alert").textContent).toContain("Too many requests"));
  });
});
