// Scopes screen (FR-CON-004, spec 008 FR-APP-005, AS-APP-31 and AS-APP-32): list, register, edit with If-Match, delete after typing the name; built-in scopes are read-only.
import axe from "axe-core";
import { cleanup, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it } from "vitest";
import { ScopesScreen, type ScopesScreenProps } from "../src/features/scopes/ScopesScreen.js";

const base = "*/bff/api/organizations/t-1/scopes";
const orders = { id: "s1", name: "orders.read", displayName: "Read orders", description: "Your orders", builtIn: false, consentRequired: false };
const openid = { id: null, name: "openid", displayName: null, description: null, builtIn: true, consentRequired: false };
const calls: { method: string; csrf: string | null; ifMatch: string | null; body: unknown }[] = [];
let items: unknown[] = [openid, orders];

async function record(request: Request) {
  calls.push({ method: request.method, csrf: request.headers.get("x-csrf-token"), ifMatch: request.headers.get("if-match"), body: await request.json().catch(() => null) });
}

const server = setupServer(
  http.get(base, () => HttpResponse.json({ items, nextCursor: null })),
  http.get(`${base}/orders.read`, () => HttpResponse.json(orders, { headers: { ETag: '"2"' } })),
  http.post(base, async ({ request }) => {
    await record(request);
    return HttpResponse.json(orders, { status: 201 });
  }),
  http.patch(`${base}/orders.read`, async ({ request }) => {
    await record(request);
    return HttpResponse.json(orders, { headers: { ETag: '"3"' } });
  }),
  http.delete(`${base}/orders.read`, async ({ request }) => {
    await record(request);
    items = [openid];
    return new HttpResponse(null, { status: 204 });
  }),
);

beforeAll(() => server.listen());
beforeEach(() => {
  items = [openid, orders];
  calls.length = 0;
});
afterEach(() => {
  cleanup();
  server.resetHandlers();
});
afterAll(() => server.close());

function show(props: Partial<ScopesScreenProps> = {}) {
  return render(<ScopesScreen organizationId="t-1" getCsrfToken={() => "tok"} canCreate canUpdate canDelete {...props} />);
}

describe("scopes [FR=FR-CON-004] [AS=AS-APP-31]", () => {
  it("lists the scopes, offers nothing on a built-in one and passes axe", async () => {
    const view = show();
    expect(await screen.findByText("Read orders")).toBeTruthy();
    expect(screen.getByText("Built in")).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Edit openid" })).toBeNull();
    expect(screen.queryByRole("button", { name: "Delete openid" })).toBeNull();
    expect((await axe.run(view.container, { rules: { "color-contrast": { enabled: false } } })).violations).toEqual([]);
  });

  it("offers no change to someone who may only read", async () => {
    show({ canCreate: false, canUpdate: false, canDelete: false });
    await screen.findByText("Read orders");
    expect(screen.queryByRole("button")).toBeNull();
  });

  it("registers a scope", async () => {
    show();
    await userEvent.click(await screen.findByRole("button", { name: "New scope" }));
    await userEvent.type(screen.getByLabelText("Name (cannot be changed later)"), "invoices.read");
    await userEvent.type(screen.getByLabelText("Title shown to people (optional)"), "Read invoices");
    await userEvent.click(screen.getByRole("button", { name: "Create scope" }));

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0]).toMatchObject({ method: "POST", csrf: "tok", body: { name: "invoices.read", displayName: "Read invoices", description: "", consentRequired: false } });
  });

  it("updates with the version it read", async () => {
    show();
    await userEvent.click(await screen.findByRole("button", { name: "Edit orders.read" }));
    const form = await screen.findByRole("form", { name: "Edit orders.read" });
    await userEvent.clear(within(form).getByLabelText("Description shown to people (optional)"));
    await userEvent.click(within(form).getByRole("button", { name: "Save scope" }));

    expect(await screen.findByText("Scope saved.")).toBeTruthy();
    expect(calls[0]).toMatchObject({ method: "PATCH", ifMatch: '"2"', body: { displayName: "Read orders", description: "" } });
  });

  it("sets whether people must approve a scope, and shows it [AS=AS-APP-09]", async () => {
    server.use(http.get(`${base}/orders.read`, () => HttpResponse.json({ ...orders, consentRequired: true }, { headers: { ETag: '"2"' } })));
    items = [openid, { ...orders, consentRequired: true }];
    show();
    expect(await screen.findByText("Required")).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "Edit orders.read" }));
    const box = within(await screen.findByRole("form", { name: "Edit orders.read" })).getByRole<HTMLInputElement>("checkbox", { name: "People must approve this scope" });
    expect(box.checked).toBe(true);
    await userEvent.click(box);
    await userEvent.click(screen.getByRole("button", { name: "Save scope" }));

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0]).toMatchObject({ method: "PATCH", body: { consentRequired: false } });
  });

  it("registers claim mappings with their types [AS=AS-APP-34]", async () => {
    show();
    await userEvent.click(await screen.findByRole("button", { name: "New scope" }));
    await userEvent.type(screen.getByLabelText("Name (cannot be changed later)"), "hr");
    await userEvent.click(screen.getByRole("button", { name: "Add claim" }));
    const first = screen.getByRole("group", { name: "Claim 1" });
    await userEvent.type(within(first).getByLabelText("Claim name"), "department");
    await userEvent.type(within(first).getByLabelText("User attribute"), "dept");
    await userEvent.click(screen.getByRole("button", { name: "Add claim" }));
    const second = screen.getByRole("group", { name: "Claim 2" });
    await userEvent.type(within(second).getByLabelText("Claim name"), "quota");
    await userEvent.selectOptions(within(second).getByLabelText("Source"), "constant");
    await userEvent.selectOptions(within(second).getByLabelText("Value type"), "number");
    await userEvent.type(within(second).getByLabelText("Value"), "25");
    await userEvent.click(screen.getByRole("button", { name: "Add claim" }));
    const third = screen.getByRole("group", { name: "Claim 3" });
    await userEvent.type(within(third).getByLabelText("Claim name"), "beta");
    await userEvent.selectOptions(within(third).getByLabelText("Source"), "constant");
    await userEvent.selectOptions(within(third).getByLabelText("Value type"), "boolean");
    await userEvent.click(screen.getByRole("button", { name: "Create scope" }));

    await waitFor(() => expect(calls).toHaveLength(1));
    expect((calls[0]!.body as { claims: unknown }).claims).toEqual([
      { claim: "department", kind: "attribute", attribute: "dept" },
      { claim: "quota", kind: "constant", value: 25 },
      { claim: "beta", kind: "constant", value: true },
    ]);
  });

  it("sends claim mappings on an edit only when they changed [AS=AS-APP-37]", async () => {
    const mapped = { ...orders, claims: [{ claim: "tier", kind: "constant", value: "gold" }] };
    server.use(http.get(`${base}/orders.read`, () => HttpResponse.json(mapped, { headers: { ETag: '"2"' } })));
    items = [openid, mapped];
    show();
    expect(await screen.findByText("tier")).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "Edit orders.read" }));
    await userEvent.click(within(await screen.findByRole("form", { name: "Edit orders.read" })).getByRole("button", { name: "Save scope" }));
    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0]!.body).not.toHaveProperty("claims");

    await userEvent.click(await screen.findByRole("button", { name: "Edit orders.read" }));
    await userEvent.click(within(await screen.findByRole("group", { name: "Claim 1" })).getByRole("button", { name: "Remove claim 1" }));
    await userEvent.click(screen.getByRole("button", { name: "Save scope" }));
    await waitFor(() => expect(calls).toHaveLength(2));
    expect(calls[1]).toMatchObject({ method: "PATCH", body: { claims: [] } });
  });

  it("sets the permissions a scope requires, and an empty field removes them [AS=AS-APP-39]", async () => {
    const limited = { ...orders, requiredPermissions: ["orders.view"] };
    server.use(http.get(`${base}/orders.read`, () => HttpResponse.json(limited, { headers: { ETag: '"2"' } })));
    items = [openid, limited];
    show();
    expect(await screen.findByText("orders.view")).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "Edit orders.read" }));
    const field = within(await screen.findByRole("form", { name: "Edit orders.read" })).getByLabelText<HTMLInputElement>("Required permissions (optional)");
    expect(field.value).toBe("orders.view");
    await userEvent.clear(field);
    await userEvent.type(field, "orders.view, orders.edit");
    await userEvent.click(screen.getByRole("button", { name: "Save scope" }));
    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0]).toMatchObject({ method: "PATCH", body: { requiredPermissions: ["orders.view", "orders.edit"] } });

    await userEvent.click(await screen.findByRole("button", { name: "Edit orders.read" }));
    await userEvent.clear(within(await screen.findByRole("form", { name: "Edit orders.read" })).getByLabelText("Required permissions (optional)"));
    await userEvent.click(screen.getByRole("button", { name: "Save scope" }));
    await waitFor(() => expect(calls).toHaveLength(2));
    expect(calls[1]).toMatchObject({ body: { requiredPermissions: [] } });
  });

  it("passes axe with the claim fields open", async () => {
    const view = show();
    await userEvent.click(await screen.findByRole("button", { name: "New scope" }));
    await userEvent.click(screen.getByRole("button", { name: "Add claim" }));
    expect((await axe.run(view.container, { rules: { "color-contrast": { enabled: false } } })).violations).toEqual([]);
  });

  it("deletes after the name is typed", async () => {
    show();
    await userEvent.click(await screen.findByRole("button", { name: "Delete orders.read" }));
    const dialog = await screen.findByRole("alertdialog").catch(() => screen.findByRole("dialog"));
    await userEvent.type(within(dialog).getByRole("textbox"), "orders.read");
    await userEvent.click(within(dialog).getByRole("button", { name: "Delete" }));

    await waitFor(() => expect(screen.queryByText("Read orders")).toBeNull());
    expect(calls[0]).toMatchObject({ method: "DELETE" });
  });

  it("says why a scope in use is not deleted", async () => {
    server.use(http.delete(`${base}/orders.read`, () => HttpResponse.json({ status: 409, code: "scope.in_use", title: "An application or a resource holds this scope.", correlationId: "c-1" }, { status: 409 })));
    show();
    await userEvent.click(await screen.findByRole("button", { name: "Delete orders.read" }));
    const dialog = await screen.findByRole("alertdialog").catch(() => screen.findByRole("dialog"));
    await userEvent.type(within(dialog).getByRole("textbox"), "orders.read");
    await userEvent.click(within(dialog).getByRole("button", { name: "Delete" }));

    expect((await screen.findByRole("alert")).textContent).toContain("scope.in_use");
  });
});
