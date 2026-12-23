// Roles screen (FR-CON-004, spec 013): built-in roles are read only; custom roles are created, changed against the version read, and deleted.
import axe from "axe-core";
import { cleanup, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it } from "vitest";
import { RolesScreen } from "../src/features/roles/RolesScreen.js";

const base = "*/bff/api/organizations/t-1/roles";
const auditor = { id: "auditor", name: "Auditor", builtIn: true, permissions: ["audit.read", "user.read"] };
const helpdesk = { id: "r1", name: "Helpdesk", builtIn: false, permissions: ["user.read"] };
const calls: { method: string; body: unknown; ifMatch: string | null }[] = [];

async function record(request: Request) {
  calls.push({ method: request.method, body: await request.json().catch(() => null), ifMatch: request.headers.get("if-match") });
}

const server = setupServer(
  http.get(base, () => HttpResponse.json({ items: [auditor, helpdesk], nextCursor: null })),
  http.get(`${base}/r1`, () => HttpResponse.json(helpdesk, { headers: { ETag: '"3"' } })),
  http.post(base, async ({ request }) => {
    await record(request);
    return HttpResponse.json(helpdesk, { status: 201 });
  }),
  http.patch(`${base}/r1`, async ({ request }) => {
    await record(request);
    return HttpResponse.json(helpdesk);
  }),
  http.delete(`${base}/r1`, async ({ request }) => {
    await record(request);
    return new HttpResponse(null, { status: 204 });
  }),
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

const show = (canManage = true) => render(<RolesScreen organizationId="t-1" getCsrfToken={() => "tok"} canManage={canManage} />);

describe("roles [FR=FR-CON-004]", () => {
  it("lists roles, changes only custom ones, and passes axe", async () => {
    const view = show();
    expect(await screen.findByText("Helpdesk")).toBeTruthy();
    expect(screen.getByRole("button", { name: "Edit Helpdesk" })).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Edit Auditor" })).toBeNull();
    expect((await axe.run(view.container, { rules: { "color-contrast": { enabled: false } } })).violations).toEqual([]);
  });

  it("creates a role from the permissions chosen", async () => {
    show();
    await userEvent.click(await screen.findByRole("button", { name: "New role" }));
    await userEvent.type(await screen.findByLabelText("Role name"), "Reader");
    await userEvent.click(screen.getByRole("checkbox", { name: "audit.read" }));
    await userEvent.click(screen.getByRole("button", { name: "Create role" }));
    expect(await screen.findByText("Role Reader created.")).toBeTruthy();
    expect(calls[0]).toMatchObject({ method: "POST", body: { name: "Reader", permissions: ["audit.read"] } });
  });

  it("changes a role against the version it opened", async () => {
    show();
    await userEvent.click(await screen.findByRole("button", { name: "Edit Helpdesk" }));
    await screen.findByRole("button", { name: "Save role" });
    await userEvent.click(screen.getByRole("checkbox", { name: "audit.read" }));
    await userEvent.click(screen.getByRole("button", { name: "Save role" }));
    expect(await screen.findByText("Role Helpdesk saved.")).toBeTruthy();
    expect(calls[0]).toMatchObject({ method: "PATCH", ifMatch: '"3"', body: { name: "Helpdesk", permissions: ["audit.read", "user.read"] } });
  });

  it("deletes after the name is typed and shows a refusal", async () => {
    show();
    await userEvent.click(await screen.findByRole("button", { name: "Delete Helpdesk" }));
    const dialog = await screen.findByRole("alertdialog");
    await userEvent.type(within(dialog).getByRole("textbox"), "Helpdesk");
    server.use(http.delete(`${base}/r1`, () => HttpResponse.json({ status: 409, code: "role.in_use", title: "The role is still assigned." }, { status: 409 })));
    await userEvent.click(within(dialog).getByRole("button", { name: "Delete" }));
    expect((await screen.findByRole("alert")).textContent).toContain("The role is still assigned.");
  });

  it("offers no change without the permission", async () => {
    show(false);
    await screen.findByText("Helpdesk");
    expect(screen.queryAllByRole("button")).toHaveLength(0);
  });
});
