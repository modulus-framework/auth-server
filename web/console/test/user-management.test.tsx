// User management on the users screen (FR-CON-004, spec 004): create, invite, lifecycle with a reason, edit, require a password change.
import axe from "axe-core";
import { cleanup, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import { UsersScreen } from "../src/features/users/UsersScreen.js";

const base = "*/bff/api/organizations/t-1/users";
const jane = { id: "u1", username: "jane", status: "Active", email: "jane@acme.example", emailVerified: true, displayName: "Jane" };
const pat = { id: "u2", username: "pat", status: "Pending", email: "pat@acme.example", emailVerified: false, displayName: "Pat" };
const calls: { method: string; path: string; body: unknown; ifMatch: string | null }[] = [];

async function record(request: Request) {
  calls.push({ method: request.method, path: new URL(request.url).pathname.replace("/bff/api/organizations/t-1/users", ""), body: await request.json().catch(() => null), ifMatch: request.headers.get("if-match") });
}
const ok = (body: unknown, status = 200) => async ({ request }: { request: Request }) => {
  await record(request);
  return status === 204 ? new HttpResponse(null, { status }) : HttpResponse.json(body as never, { status });
};

const roles = "*/bff/api/organizations/t-1/roles";
const assignments = "*/bff/api/organizations/t-1/role-assignments";

const server = setupServer(
  http.get(roles, ({ request }) =>
    HttpResponse.json(
      new URL(request.url).searchParams.has("cursor")
        ? { items: [{ id: "r1", name: "Helpdesk", builtIn: false, permissions: [] }], nextCursor: null }
        : { items: [{ id: "auditor", name: "Auditor", builtIn: true, permissions: [] }], nextCursor: "next" },
    ),
  ),
  http.get(assignments, () => HttpResponse.json({ assignments: [{ subjectId: "u1", roleRef: "auditor" }] }, { headers: { ETag: '"v1"' } })),
  http.put(assignments, async ({ request }) => {
    calls.push({ method: "PUT", path: "/role-assignments", body: await request.json(), ifMatch: request.headers.get("if-match") });
    return HttpResponse.json({ assignments: [] });
  }),
  http.get(base, () => HttpResponse.json({ items: [jane, pat], nextCursor: null })),
  http.get(`${base}/u1`, () => HttpResponse.json(jane, { headers: { ETag: '"7"' } })),
  http.patch(`${base}/u1`, ok(jane)),
  http.post(base, ok({ ...pat, id: "u3", username: "new" }, 201)),
  http.post(`${base}/u3/invitation`, ok({ status: "pending", issuedAt: "2026-12-03T00:00:00Z", expiresAt: "2026-12-10T00:00:00Z", notificationQueued: true })),
  http.get(`${base}/u2/invitation`, () => HttpResponse.json({ status: "expired", issuedAt: "2026-11-01T00:00:00Z", expiresAt: "2026-11-08T00:00:00Z" })),
  http.delete(`${base}/u2/invitation`, ok({ status: "revoked", issuedAt: "2026-12-03T00:00:00Z", expiresAt: "2026-12-10T00:00:00Z" })),
  http.post(`${base}/u1\\:suspend`, ok({ userId: "u1", status: "Suspended" })),
  http.post(`${base}/u1\\:require-password-change`, ok(null, 204)),
  http.post(`${base}/u1/mfa\\:reset`, ok(null, 204)),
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

const all = ["user.create", "user.invite", "user.update", "user.suspend", "user.activate", "user.deactivate", "user.archive", "user.restore", "user.unlock", "user.require_password_change", "user.mfa.reset"];

function show(capabilities: string[] = all, reauthenticate = vi.fn(async () => undefined)) {
  const view = render(<UsersScreen organizationId="t-1" getCsrfToken={() => "tok"} capabilities={capabilities} reauthenticate={reauthenticate} />);
  return { view, reauthenticate };
}
const newUser = async () => userEvent.click(await screen.findByRole("button", { name: "New user" }));
const tab = async (name: string) => userEvent.click(await screen.findByRole("tab", { name }));
const manage = async (name: string) => userEvent.click(await screen.findByRole("button", { name: `Manage ${name}` }));
async function confirm(username: string, label: string, reason?: string) {
  const dialog = await screen.findByRole("alertdialog");
  await userEvent.type(within(dialog).getByRole("textbox", { name: /to confirm/ }), username);
  if (reason !== undefined) await userEvent.type(within(dialog).getByLabelText("Reason"), reason);
  await userEvent.click(within(dialog).getByRole("button", { name: label }));
}

describe("user management [FR=FR-CON-004]", () => {
  it("creates a user and then sends the invitation", async () => {
    const { view } = show();
    await newUser();
    await userEvent.type(screen.getByLabelText("Username"), "new");
    await userEvent.type(screen.getByLabelText("Email"), "new@acme.example");
    await userEvent.click(screen.getByRole("button", { name: "Create user" }));

    expect(await screen.findByText("User new created. The invitation is queued for delivery.")).toBeTruthy();
    expect(calls.map((c) => [c.method, c.path])).toEqual([["POST", ""], ["POST", "/u3/invitation"]]);
    expect(calls[0]!.body).toEqual({ username: "new", email: "new@acme.example" });
    expect((await axe.run(view.container, { rules: { "color-contrast": { enabled: false } } })).violations).toEqual([]);
  });

  it("says when the user was created but the invitation was not", async () => {
    server.use(http.post(`${base}/u3/invitation`, () => HttpResponse.json({ status: 403, code: "authz.denied", title: "Not allowed" }, { status: 403 })));
    show();
    await newUser();
    await userEvent.type(screen.getByLabelText("Username"), "new");
    await userEvent.type(screen.getByLabelText("Email"), "new@acme.example");
    await userEvent.click(screen.getByRole("button", { name: "Create user" }));
    expect((await screen.findByRole("alert")).textContent).toContain("Not allowed");
    expect(screen.getByText("User new created, but no invitation was sent.")).toBeTruthy();
  });

  it("offers only what the status allows", async () => {
    show();
    await manage("pat");
    expect(screen.getByRole("button", { name: "Send invitation" })).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Suspend" })).toBeNull();
    await userEvent.click(screen.getByRole("button", { name: "Invitation status" }));
    expect(await screen.findByText("Invitation expired, expires 2026-11-08.")).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "Revoke invitation" }));
    expect(await screen.findByText("Invitation revoked.")).toBeTruthy();
  });

  it("suspends only with the username typed and a reason", async () => {
    show();
    await manage("jane");
    await userEvent.click(screen.getByRole("button", { name: "Suspend" }));
    await confirm("jane", "Suspend", "left the team");
    expect(await screen.findByText("Suspend: done.")).toBeTruthy();
    expect(calls[0]).toMatchObject({ path: "/u1:suspend", body: { reason: "left the team" } });
  });

  it("requires a password change, re-authenticating when the server asks", async () => {
    const { reauthenticate } = show();
    await manage("jane");
    await userEvent.click(screen.getByRole("button", { name: "Require password change" }));
    await confirm("jane", "Require password change");
    expect(await screen.findByText("Require password change: done.")).toBeTruthy();
    expect(reauthenticate).not.toHaveBeenCalled();

    server.use(http.post(`${base}/u1\\:require-password-change`, () => HttpResponse.json({ status: 403, code: "auth.step_up_required", title: "Sign in again." }, { status: 403 })));
    await userEvent.click(await screen.findByRole("button", { name: "Require password change" }));
    await confirm("jane", "Require password change");
    await vi.waitFor(() => expect(reauthenticate).toHaveBeenCalled());
  });

  it("resets two-step verification only after the username is typed, sending no body", async () => {
    show();
    await manage("jane");
    await userEvent.click(screen.getByRole("button", { name: "Reset two-step verification" }));
    expect(calls).toHaveLength(0);
    await confirm("jane", "Reset two-step verification");
    expect(await screen.findByText("Reset two-step verification: done.")).toBeTruthy();
    expect(calls[0]).toMatchObject({ path: "/u1/mfa:reset", body: null });
  });

  it("edits the display name against the version it read", async () => {
    show();
    await manage("jane");
    const field = screen.getByLabelText("Display name of jane");
    await userEvent.clear(field);
    await userEvent.type(field, "Jane D");
    await userEvent.click(screen.getByRole("button", { name: "Save name" }));
    expect(await screen.findByText("Name saved.")).toBeTruthy();
    expect(calls[0]).toMatchObject({ method: "PATCH", ifMatch: '"7"', body: { displayName: "Jane D" } });
  });

  it("shows the roles a user holds and saves the whole set", async () => {
    show(["role.read", "role.assign"]);
    await manage("jane");
    await tab("Roles");
    const auditorBox = await screen.findByRole("checkbox", { name: "Auditor" });
    expect((auditorBox as HTMLInputElement).checked).toBe(true);
    await userEvent.click(screen.getByRole("checkbox", { name: "Helpdesk" }));
    await userEvent.click(screen.getByRole("button", { name: "Save roles" }));
    expect(await screen.findByText("Roles saved.")).toBeTruthy();
    expect(calls[0]!.body).toEqual({ assignments: [{ subjectType: "user", subjectId: "u1", roleId: "auditor" }, { subjectType: "user", subjectId: "u1", roleId: "r1" }] });
    expect(calls[0]!.ifMatch).toBe('"v1"');

    // The server takes no empty set.
    await userEvent.click(screen.getByRole("checkbox", { name: "Auditor" }));
    await userEvent.click(screen.getByRole("checkbox", { name: "Helpdesk" }));
    expect((screen.getByRole("button", { name: "Save roles" }) as HTMLButtonElement).disabled).toBe(true);
  });

  it("offers no roles form when the current roles cannot be read", async () => {
    server.use(http.get(assignments, () => HttpResponse.json({ status: 403, code: "authz.denied", title: "Not allowed" }, { status: 403 })));
    show(["role.read", "role.assign"]);
    await manage("jane");
    expect((await screen.findByRole("alert")).textContent).toContain("Not allowed");
    expect(screen.queryByRole("button", { name: "Save roles" })).toBeNull();
  });

  it("offers nothing without permission", async () => {
    show([]);
    await screen.findByRole("table");
    // Searching only reads, so it stays.
    expect(screen.queryAllByRole("button").map((b) => b.textContent)).toEqual(["Search"]);
  });
});
