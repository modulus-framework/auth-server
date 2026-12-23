// Organization administration (FR-CON-004, spec 001): create, lifecycle, owner invitation, import, reserved slugs; rename and export from inside the organization.
import { cleanup, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it } from "vitest";
import { OwnOrganization } from "../src/features/organizations/OrganizationAdmin.js";
import { OrganizationsScreen } from "../src/features/organizations/OrganizationsScreen.js";

const root = "*/bff/api/organizations";
const calls: { path: string; body: unknown; ifMatch: string | null; key: string | null }[] = [];
const record = (answer: object, status = 200) => async ({ request }: { request: Request }) => {
  calls.push({
    path: new URL(request.url).pathname.replace("/bff/api/", ""),
    body: await request.json().catch(() => null),
    ifMatch: request.headers.get("if-match"),
    key: request.headers.get("idempotency-key"),
  });
  return HttpResponse.json(answer, { status });
};
const org = (id: string, name: string, status: string) => ({ id, slug: name.toLowerCase(), name, status, primaryHostname: `${name.toLowerCase()}.test` });

const server = setupServer(
  http.get(root, () => HttpResponse.json({ items: [org("s", "Sus", "Suspended"), org("a", "Arc", "Archived"), org("p", "Pen", "PendingDeletion")], nextCursor: null })),
  http.post(root, record(org("n", "New", "Provisioning"), 202)),
  http.post(`${root}/s\\:archive`, record(org("s", "Sus", "Archived"))),
  http.put(`${root}/s/owner-invitation`, record({ organizationId: "s", status: "pending" }, 202)),
  http.post(`${root}\\:import`, record({ dryRun: true, diff: [{ add: "role" }] })),
  http.get("*/bff/api/reserved-slugs", () => HttpResponse.json({ items: [{ slug: "admin", reason: "system" }], nextCursor: null }, { headers: { ETag: '"v1"' } })),
  http.put("*/bff/api/reserved-slugs", record({ items: [], nextCursor: null })),
  http.get(`${root}/t`, () => HttpResponse.json(org("t", "Ten", "Active"), { headers: { ETag: '"4"' } })),
  http.patch(`${root}/t`, record(org("t", "Tenant", "Active"))),
  http.post(`${root}/t/config\\:export`, record({ schemaVersion: 1 })),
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

const all = ["organization.create", "organization.suspend", "organization.archive", "organization.delete", "organization.restore", "organization.config.import", "platform.reserved_slugs.manage"];
const show = (capabilities = all) => render(<OrganizationsScreen getCsrfToken={() => "tok"} capabilities={capabilities} />);

describe("organization administration [FR=FR-CON-004]", () => {
  it("creates an organization with an idempotency key", async () => {
    show();
    await userEvent.click(await screen.findByRole("button", { name: "New organization" }));
    await userEvent.type(await screen.findByLabelText("Name"), "New");
    await userEvent.type(screen.getByLabelText("Slug"), "new");
    await userEvent.type(screen.getByLabelText("Hostname"), "new.test");
    await userEvent.type(screen.getByLabelText("First owner's email"), "o@new.test");
    await userEvent.click(screen.getByRole("button", { name: "Create organization" }));
    await screen.findByText("Organization requested; it appears as Provisioning until ready.");
    expect(calls[0]!.body).toEqual({ name: "New", slug: "new", primaryHostname: "new.test", ownerEmail: "o@new.test" });
    expect(calls[0]!.key).toBeTruthy();
  });

  it("offers only the lifecycle actions the state and permissions allow", async () => {
    show();
    for (const name of ["Activate Sus", "Archive Sus", "Activate Arc", "Delete Arc", "Restore Pen"]) expect(await screen.findByRole("button", { name })).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Delete Sus" })).toBeNull();
    await userEvent.click(screen.getByRole("button", { name: "Archive Sus" }));
    const dialog = await screen.findByRole("alertdialog");
    const [confirmation, reason] = within(dialog).getAllByRole("textbox");
    await userEvent.type(confirmation!, "sus");
    await userEvent.type(reason!, "closed");
    await userEvent.click(within(dialog).getByRole("button", { name: "Archive" }));
    await expect.poll(() => calls[0]?.body).toEqual({ reason: "closed" });
  });

  it("hides what the caller may not do", async () => {
    show([]);
    await screen.findByText("Sus");
    expect(screen.queryByRole("button", { name: /Create|Activate|Delete|Restore|Import|Reserved|invitation/i })).toBeNull();
  });

  it("replaces the owner invitation", async () => {
    show();
    await userEvent.click(await screen.findByRole("button", { name: "Owner invitation for Sus" }));
    await userEvent.type(screen.getByLabelText("New owner address"), "b@sus.test");
    await userEvent.click(screen.getByRole("button", { name: "Send to this address" }));
    await screen.findByText("Invitation on its way.");
    expect(calls[0]).toMatchObject({ path: "organizations/s/owner-invitation", body: { ownerEmail: "b@sus.test" } });
  });

  it("checks an import before it creates anything, and edits reserved slugs", async () => {
    show();
    await userEvent.click(await screen.findByRole("button", { name: "Import configuration" }));
    await userEvent.click(screen.getByLabelText("Configuration (JSON)"));
    await userEvent.paste('{"schemaVersion":1}');
    await userEvent.click(screen.getByRole("button", { name: "Check without creating" }));
    expect(await screen.findByText(/"add": "role"/)).toBeTruthy();
    expect(calls[0]!.body).toEqual({ document: { schemaVersion: 1 }, dryRun: true });
    await userEvent.click(screen.getByRole("button", { name: "Organizations" }));
    await userEvent.click(screen.getByRole("button", { name: "Reserved slugs" }));
    await userEvent.click(await screen.findByRole("button", { name: "Remove admin" }));
    await userEvent.click(screen.getByRole("button", { name: "Save reserved slugs" }));
    await expect.poll(() => calls[1]?.body).toEqual([]);
    expect(calls[1]!.ifMatch).toBe('"v1"');
  });

  it("renames against the version read, and exports", async () => {
    render(<OwnOrganization organizationId="t" getCsrfToken={() => "tok"} canRename canExport />);
    const name = await screen.findByDisplayValue("Ten");
    await userEvent.clear(name);
    await userEvent.type(name, "Tenant");
    await userEvent.click(screen.getByRole("button", { name: "Rename organization" }));
    await screen.findByText("Organization renamed.");
    expect(calls[0]).toMatchObject({ ifMatch: '"4"', body: { name: "Tenant" } });
    await userEvent.click(screen.getByRole("button", { name: "Export configuration" }));
    expect(await screen.findByDisplayValue(/"schemaVersion": 1/)).toBeTruthy();
  });
});
