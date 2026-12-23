// Resources screen (FR-CON-004, spec 008 FR-APP-005, AS-APP-22 and AS-APP-23): list, create, edit with If-Match, delete after typing the name.
import axe from "axe-core";
import { cleanup, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import { ResourcesScreen, type ResourcesScreenProps } from "../src/features/resources/ResourcesScreen.js";

const base = "*/bff/api/organizations/t-1/resources";
const billing = { id: "r1", identifier: "https://billing.example", name: "Billing", scopes: ["billing.read"], sensitive: false, introspectionClientId: "billing-api" };
const calls: { method: string; csrf: string | null; ifMatch: string | null; body: unknown }[] = [];
let items = [billing];

async function record(request: Request) {
  calls.push({ method: request.method, csrf: request.headers.get("x-csrf-token"), ifMatch: request.headers.get("if-match"), body: await request.json().catch(() => null) });
}

const server = setupServer(
  http.get(base, () => HttpResponse.json({ items, nextCursor: null })),
  http.get(`${base}/r1`, () => HttpResponse.json(billing, { headers: { ETag: '"3"' } })),
  http.post(base, async ({ request }) => {
    await record(request);
    return HttpResponse.json({ ...billing, id: "r2" }, { status: 201 });
  }),
  http.patch(`${base}/r1`, async ({ request }) => {
    await record(request);
    return HttpResponse.json(billing, { headers: { ETag: '"4"' } });
  }),
  http.delete(`${base}/r1`, async ({ request }) => {
    await record(request);
    items = [];
    return new HttpResponse(null, { status: 204 });
  }),
);

beforeAll(() => server.listen());
beforeEach(() => {
  items = [billing];
  calls.length = 0;
});
afterEach(() => {
  cleanup();
  server.resetHandlers();
});
afterAll(() => server.close());

function show(props: Partial<ResourcesScreenProps> = {}) {
  return render(<ResourcesScreen organizationId="t-1" getCsrfToken={() => "tok"} canCreate canUpdate canDelete {...props} />);
}

const problem = (status: number, code: string, title: string) => HttpResponse.json({ status, code, title, correlationId: "corr-1" }, { status });

describe("resources [FR=FR-CON-004] [AS=AS-APP-22]", () => {
  it("lists the resources of the organization and passes axe", async () => {
    const view = show();
    expect(await screen.findByText("https://billing.example")).toBeTruthy();
    expect(screen.getByText("billing.read")).toBeTruthy();
    expect(screen.getByText("billing-api")).toBeTruthy();
    expect((await axe.run(view.container, { rules: { "color-contrast": { enabled: false } } })).violations).toEqual([]);
  });

  it("creates a resource with its scopes and introspection client", async () => {
    show();
    await screen.findByText("https://billing.example");
    await userEvent.click(await screen.findByRole("button", { name: "New resource" }));
    await userEvent.type(screen.getByLabelText("Name"), "Orders");
    await userEvent.type(screen.getByLabelText("Identifier (cannot be changed later)"), "https://orders.example");
    await userEvent.type(screen.getByLabelText("Scopes (separated by spaces)"), "orders.read  orders.write");
    await userEvent.click(screen.getByRole("button", { name: "Create resource" }));

    await waitFor(() => expect(calls).toHaveLength(1));
    // An empty introspection client is sent as none, not as an empty client id.
    expect(calls[0]).toMatchObject({ csrf: "tok", body: { name: "Orders", identifier: "https://orders.example", scopes: ["orders.read", "orders.write"], introspectionClientId: null } });
  });

  it("updates with the version it read and keeps the identifier", async () => {
    show();
    await userEvent.click(await screen.findByRole("button", { name: "Edit Billing" }));
    const form = await screen.findByRole("form", { name: "Edit Billing" });
    const name = within(form).getByLabelText("Resource name");
    await userEvent.clear(name);
    await userEvent.type(name, "Invoices");
    await userEvent.clear(within(form).getByLabelText("Client that may introspect"));
    await userEvent.click(within(form).getByRole("button", { name: "Save resource" }));

    expect(await screen.findByText("Resource saved.")).toBeTruthy();
    expect(calls[0]).toMatchObject({ method: "PATCH", ifMatch: '"3"', body: { identifier: "https://billing.example", name: "Invoices", scopes: ["billing.read"], introspectionClientId: null } });
  });

  it("says when someone else changed the resource, with the code [AS=AS-APP-22]", async () => {
    server.use(http.patch(`${base}/r1`, () => problem(412, "resource.stale_version", "The resource was changed by someone else; reload and retry.")));
    show();
    await userEvent.click(await screen.findByRole("button", { name: "Edit Billing" }));
    await userEvent.click(await screen.findByRole("button", { name: "Save resource" }));

    const alert = await screen.findByRole("alert");
    expect(alert.textContent).toContain("changed by someone else");
    expect(alert.textContent).toContain("resource.stale_version");
    expect(screen.getByRole("button", { name: "Reload resource" })).toBeTruthy();
  });

  it("shows what the server refused [AS=AS-APP-23]", async () => {
    server.use(http.post(base, () => problem(409, "resource.scope_taken", "A scope belongs to at most one resource; another resource owns one of these.")));
    show();
    await screen.findByText("https://billing.example");
    await userEvent.click(await screen.findByRole("button", { name: "New resource" }));
    await userEvent.type(screen.getByLabelText("Name"), "x");
    await userEvent.type(screen.getByLabelText("Identifier (cannot be changed later)"), "https://x.example");
    await userEvent.click(screen.getByRole("button", { name: "Create resource" }));

    const alert = await screen.findByRole("alert");
    expect(alert.textContent).toContain("another resource owns one of these");
    expect(alert.textContent).toContain("resource.scope_taken");
    expect(alert.textContent).toContain("corr-1");
  });

  it("deletes only after the name is typed", async () => {
    show();
    await userEvent.click(await screen.findByRole("button", { name: "Delete Billing" }));
    expect(calls).toHaveLength(0);
    const dialog = await screen.findByRole("alertdialog");
    await userEvent.type(within(dialog).getByRole("textbox"), "Billing");
    await userEvent.click(within(dialog).getByRole("button", { name: "Delete" }));
    expect(await screen.findByText("No resources yet.")).toBeTruthy();
    expect(calls[0]).toMatchObject({ method: "DELETE", csrf: "tok" });
  });

  it("offers no action without its permission", async () => {
    show({ canCreate: false, canUpdate: false, canDelete: false });
    await screen.findByText("https://billing.example");
    expect(screen.queryAllByRole("button")).toHaveLength(0);
  });

  it("signs in again when the server requires it", async () => {
    server.use(http.post(base, () => problem(403, "auth.step_up_required", "Sign in again.")));
    const reauthenticate = vi.fn(async () => undefined);
    show({ reauthenticate });
    await screen.findByText("https://billing.example");
    await userEvent.click(await screen.findByRole("button", { name: "New resource" }));
    await userEvent.type(screen.getByLabelText("Name"), "x");
    await userEvent.type(screen.getByLabelText("Identifier (cannot be changed later)"), "https://x.example");
    await userEvent.click(screen.getByRole("button", { name: "Create resource" }));
    await waitFor(() => expect(reauthenticate).toHaveBeenCalled());
  });
});
