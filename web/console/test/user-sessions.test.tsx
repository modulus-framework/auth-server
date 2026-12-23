// A user's sessions on the users screen (FR-SES-003, FR-CON-004): list, end one, end all.
import axe from "axe-core";
import { cleanup, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import { UsersScreen } from "../src/features/users/UsersScreen.js";

const base = "*/bff/api/organizations/t-1/users";
const jane = { id: "u1", username: "jane", status: "Active", email: "jane@acme.example", emailVerified: true, displayName: "Jane" };
const session = (id: string, createdAt: string) => ({ id, createdAt, lastSeenAt: createdAt, idleExpiresAt: createdAt, absoluteExpiresAt: createdAt, status: "Active", current: false });
const calls: string[] = [];

const record = ({ request }: { request: Request }) => {
  calls.push(`${request.method} ${new URL(request.url).pathname.replace("/bff/api/organizations/t-1/users", "")}`);
  return new HttpResponse(null, { status: 204 });
};

const server = setupServer(
  http.get(base, () => HttpResponse.json({ items: [jane], nextCursor: null })),
  http.get(`${base}/u1/sessions`, ({ request }) =>
    HttpResponse.json(
      new URL(request.url).searchParams.has("cursor")
        ? { items: [session("s1", "2026-12-01T08:00:00Z")], nextCursor: null }
        : { items: [session("s2", "2026-12-02T09:30:00Z")], nextCursor: "next" },
    ),
  ),
  http.delete(`${base}/u1/sessions/s2`, record),
  http.post(`${base}/u1/sessions\\:revoke-all`, record),
);

beforeAll(() => server.listen());
beforeEach(() => {
  calls.length = 0;
});
afterEach(() => {
  cleanup();
  server.resetHandlers();
});
afterAll(() => server.close());

async function open(capabilities: string[] = ["session.read", "session.revoke"], reauthenticate = vi.fn(async () => undefined)) {
  const view = render(<UsersScreen organizationId="t-1" getCsrfToken={() => "tok"} capabilities={capabilities} reauthenticate={reauthenticate} />);
  await userEvent.click(await screen.findByRole("button", { name: "Manage jane" }));
  return { view, reauthenticate };
}

async function confirm(label: string) {
  const dialog = await screen.findByRole("alertdialog");
  await userEvent.type(within(dialog).getByRole("textbox", { name: /to confirm/ }), "jane");
  await userEvent.click(within(dialog).getByRole("button", { name: label }));
}

describe("a user's sessions [FR=FR-SES-003]", () => {
  it("lists them, with more on request, and passes axe", async () => {
    const { view } = await open();
    expect(await screen.findByText("2026-12-02 09:30 UTC", { selector: "td:first-child" })).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "More sessions" }));
    expect(await screen.findByText("2026-12-01 08:00 UTC", { selector: "td:first-child" })).toBeTruthy();
    expect(screen.queryByRole("button", { name: "More sessions" })).toBeNull();
    expect((await axe.run(view.container, { rules: { "color-contrast": { enabled: false } } })).violations).toEqual([]);
  });

  it("ends one session only after the username is typed", async () => {
    await open();
    await userEvent.click(await screen.findByRole("button", { name: "End session started 2026-12-02 09:30 UTC" }));
    expect(calls).toEqual([]);
    await confirm("End session");
    expect(await screen.findByText("Session ended.")).toBeTruthy();
    expect(calls).toEqual(["DELETE /u1/sessions/s2"]);
  });

  it("ends all sessions, signing in again when the server asks", async () => {
    let first = true;
    server.use(
      http.post(`${base}/u1/sessions\\:revoke-all`, (info) => {
        if (first) {
          first = false;
          return HttpResponse.json({ status: 403, code: "auth.step_up_required", title: "Sign in again" }, { status: 403 });
        }
        return record(info);
      }),
    );
    const { reauthenticate } = await open();
    await userEvent.click(await screen.findByRole("button", { name: "End all sessions" }));
    await confirm("End all sessions");
    expect(await screen.findByText("All sessions ended.")).toBeTruthy();
    expect(reauthenticate).toHaveBeenCalledTimes(1);
    expect(calls).toEqual(["POST /u1/sessions:revoke-all"]);
  });

  it("offers no way to end them without the permission, and nothing without the permission to read", async () => {
    await open(["session.read"]);
    await screen.findByRole("table", { name: "Sessions of jane" });
    expect(screen.queryByRole("button", { name: /End/ })).toBeNull();
    cleanup();
    await open(["user.update"]);
    expect(screen.queryByRole("table", { name: "Sessions of jane" })).toBeNull();
  });
});
