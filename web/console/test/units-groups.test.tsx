// Units and groups screens (spec 005): what is sent, with which version, and only what the caller may do is offered.
import axe from "axe-core";
import { cleanup, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it } from "vitest";
import { GroupsScreen } from "../src/features/groups/GroupsScreen.js";
import { UnitsScreen } from "../src/features/units/UnitsScreen.js";

const org = "*/bff/api/organizations/t-1";
const sales = { id: "u1", name: "Sales", status: "Active", depth: 1, createdAt: "2026-12-01T00:00:00Z" };
const finance = { id: "g1", name: "Finance" };
const europe = { ...sales, id: "u2", name: "Europe" };
const staff = { id: "g2", name: "Staff" };
const calls: { method: string; url: string; body: unknown; ifMatch: string | null }[] = [];

async function record(request: Request) {
  calls.push({ method: request.method, url: new URL(request.url).pathname, body: await request.json().catch(() => null), ifMatch: request.headers.get("if-match") });
}

const server = setupServer(
  http.get(`${org}/units`, () => HttpResponse.json({ items: [sales, europe], nextCursor: null })),
  http.get(`${org}/units/u1`, () => HttpResponse.json(sales, { headers: { ETag: '"2"' } })),
  http.get(`${org}/units/u1/members`, () => HttpResponse.json({ items: [], nextCursor: null })),
  http.get(`${org}/units/u1/policy`, () => HttpResponse.json({ mfaRequired: false })),
  http.put(`${org}/units/u1/policy`, async ({ request }) => {
    await record(request);
    return HttpResponse.json({ mfaRequired: true });
  }),
  http.post(`${org}/units/u1/invitations`, async ({ request }) => {
    await record(request);
    return HttpResponse.json({ id: "i1", expiresAt: "2026-12-30T00:00:00Z" }, { status: 201 });
  }),
  http.delete(`${org}/units/u1/invitations/i1`, async ({ request }) => {
    await record(request);
    return new HttpResponse(null, { status: 204 });
  }),
  http.patch(`${org}/units/u1`, async ({ request }) => {
    await record(request);
    return HttpResponse.json(sales);
  }),
  http.patch(`${org}/groups/g1`, async ({ request }) => {
    await record(request);
    return HttpResponse.json(finance);
  }),
  http.get(`${org}/applications`, () => HttpResponse.json({ items: [{ id: "a1", name: "Orders" }], nextCursor: null })),
  http.get(`${org}/groups/g1/application-assignments`, () => HttpResponse.json({ ids: [] }, { headers: { ETag: '"a0"' } })),
  http.put(`${org}/groups/g1/application-assignments`, async ({ request }) => {
    await record(request);
    return HttpResponse.json({ ids: ["a1"] });
  }),
  http.get(`${org}/users`, () => HttpResponse.json({ items: [{ id: "p1", username: "ada" }], nextCursor: null })),
  http.get(`${org}/roles`, () =>
    HttpResponse.json({ items: [{ id: "auditor", name: "Auditor", builtIn: true, permissions: [] }, { id: "organization-owner", name: "Owner", builtIn: true, permissions: [] }], nextCursor: null }),
  ),
  http.get(`${org}/groups`, () => HttpResponse.json({ items: [finance, staff], nextCursor: null })),
  http.get(`${org}/groups/g1`, () => HttpResponse.json(finance, { headers: { ETag: '"g7"' } })),
  http.get(`${org}/groups/g1/members`, () => HttpResponse.json({ items: [], nextCursor: null })),
  http.get(`${org}/groups/g1/role-assignments`, () => HttpResponse.json({ ids: [] }, { headers: { ETag: '"r0"' } })),
  http.put(`${org}/groups/g1/role-assignments`, async ({ request }) => {
    await record(request);
    return HttpResponse.json({ ids: ["auditor"] });
  }),
  http.post(`${org}/groups/g1/members`, async ({ request }) => {
    await record(request);
    return HttpResponse.json({ userId: "p1" }, { status: 201 });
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

const all = ["unit.read", "unit.create", "unit.update", "unit.delete", "unit.member.manage", "unit.policy.manage", "group.read", "group.create", "group.delete", "group.member.manage", "group.update", "app.read", "app.assign", "role.read", "role.assign", "user.read"];
const accessible = async (container: Element) => expect((await axe.run(container, { rules: { "color-contrast": { enabled: false } } })).violations).toEqual([]);

describe("units [FR=FR-ORG-005]", () => {
  it("saves the MFA rule and sends an invitation, and passes axe", async () => {
    const view = render(<UnitsScreen organizationId="t-1" getCsrfToken={() => "tok"} capabilities={all} />);
    await userEvent.click(await screen.findByRole("button", { name: "Manage Sales" }));
    await userEvent.click(await screen.findByRole("tab", { name: "Security" }));
    await userEvent.click(await screen.findByRole("checkbox", { name: /Require two-step verification/ }));
    await screen.findByText("Policy saved.");
    await userEvent.click(await screen.findByRole("tab", { name: "Members" }));
    await userEvent.type(await screen.findByLabelText("Invite by email"), "a@x.example");
    await userEvent.click(screen.getByRole("button", { name: "Send invitation" }));
    await screen.findByText("Invitation sent to a@x.example.");
    expect(calls.map((c) => c.body)).toEqual([{ mfaRequired: true }, { email: "a@x.example", role: "member" }]);
    await accessible(view.container);
  });

  it("offers a reader nothing to change", async () => {
    render(<UnitsScreen organizationId="t-1" getCsrfToken={() => "tok"} capabilities={["unit.read"]} />);
    await userEvent.click(await screen.findByRole("button", { name: "Manage Sales" }));
    const absent = (names: string[]) => names.forEach((name) => expect(screen.queryByRole("button", { name })).toBeNull());
    await screen.findByRole("tab", { name: "Members" });
    absent(["New unit", "Add member", "Send invitation"]);
    await userEvent.click(screen.getByRole("tab", { name: "Settings" }));
    absent(["Rename", "Delete unit"]);
    await userEvent.click(screen.getByRole("tab", { name: "Security" }));
    expect((screen.getByRole("checkbox", { name: /Require two-step verification/ }) as HTMLInputElement).disabled).toBe(true);
  });
});

describe("groups [FR=FR-ORG-004]", () => {
  it("gives a role against the version read, never offers the owner role, and adds a member", async () => {
    const view = render(<GroupsScreen organizationId="t-1" getCsrfToken={() => "tok"} capabilities={all} />);
    await userEvent.click(await screen.findByRole("button", { name: "Manage Finance" }));
    await userEvent.click(await screen.findByRole("tab", { name: "Roles" }));
    await userEvent.click(await screen.findByRole("checkbox", { name: "Auditor" }));
    await screen.findByText("Roles saved.");
    expect(screen.queryByRole("checkbox", { name: "Owner" })).toBeNull();
    expect(calls[0]).toMatchObject({ method: "PUT", body: { ids: ["auditor"] }, ifMatch: '"r0"' });
    await userEvent.click(await screen.findByRole("tab", { name: "Members" }));
    await userEvent.selectOptions(await screen.findByLabelText("Person to add"), "p1");
    await userEvent.click(screen.getByRole("button", { name: "Add member" }));
    await screen.findByText("Member added.");
    expect(calls[1]).toMatchObject({ method: "POST", body: { userId: "p1" } });
    await accessible(view.container);
  });
});

describe("moving and assigning [FR=FR-ORG-001, FR-ORG-004]", () => {
  it("moves a unit under another against the version read, and revokes an invitation it has sent", async () => {
    const view = render(<UnitsScreen organizationId="t-1" getCsrfToken={() => "tok"} capabilities={all} />);
    await userEvent.click(await screen.findByRole("button", { name: "Manage Sales" }));
    await userEvent.click(await screen.findByRole("tab", { name: "Settings" }));
    await userEvent.selectOptions(await screen.findByLabelText("Move inside"), "u2");
    await userEvent.click(screen.getByRole("button", { name: "Move unit" }));
    await screen.findByText("Unit moved.");
    expect(calls[0]).toMatchObject({ method: "PATCH", body: { parentId: "u2" }, ifMatch: '"2"' });

    await userEvent.click(await screen.findByRole("tab", { name: "Members" }));
    await userEvent.type(await screen.findByLabelText("Invite by email"), "a@x.example");
    await userEvent.click(screen.getByRole("button", { name: "Send invitation" }));
    await userEvent.click(await screen.findByRole("button", { name: "Revoke invitation to a@x.example" }));
    await screen.findByText("Invitation revoked.");
    expect(calls[2]).toMatchObject({ method: "DELETE", url: "/bff/api/organizations/t-1/units/u1/invitations/i1" });
    expect(screen.queryByRole("button", { name: "Revoke invitation to a@x.example" })).toBeNull();
    await accessible(view.container);
  });

  it("moves a group against the group's version and gives it an application against the assignments' version", async () => {
    const view = render(<GroupsScreen organizationId="t-1" getCsrfToken={() => "tok"} capabilities={all} />);
    await userEvent.click(await screen.findByRole("button", { name: "Manage Finance" }));
    await userEvent.click(await screen.findByRole("tab", { name: "Applications" }));
    await userEvent.click(await screen.findByRole("checkbox", { name: "Orders" }));
    await screen.findByText("Applications saved.");
    expect(calls[0]).toMatchObject({ method: "PUT", body: { ids: ["a1"] }, ifMatch: '"a0"' });
    await userEvent.click(await screen.findByRole("tab", { name: "Settings" }));
    await userEvent.selectOptions(await screen.findByLabelText("Move inside"), "g2");
    await userEvent.click(screen.getByRole("button", { name: "Move group" }));
    await screen.findByText("Group moved.");
    expect(calls[1]).toMatchObject({ method: "PATCH", body: { parentId: "g2" }, ifMatch: '"g7"' });
    await accessible(view.container);
  });
});
