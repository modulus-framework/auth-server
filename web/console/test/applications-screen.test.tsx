// Applications screen (FR-CON-004, spec 008): list, register with the secret shown once, deactivate, rotate the secret.
import axe from "axe-core";
import { cleanup, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import { ApplicationsScreen, type ApplicationsScreenProps } from "../src/features/applications/ApplicationsScreen.js";

const base = "*/bff/api/organizations/t-1/applications";
const orders = { id: "a1", clientId: "orders-client", name: "Orders", type: "web", status: "Active", firstParty: false, consentMode: "required", grantTypes: ["authorization_code"], allowedScopes: ["openid"], redirectUris: ["https://orders.example/cb"], mfaRequired: false };
const posts: { url: string; csrf: string | null; body: unknown }[] = [];
let items = [orders];

async function record(request: Request) {
  posts.push({ url: new URL(request.url).pathname, csrf: request.headers.get("x-csrf-token"), body: await request.json().catch(() => null) });
}

const server = setupServer(
  http.get(base, () => HttpResponse.json({ items, nextCursor: null })),
  http.post(base, async ({ request }) => {
    await record(request);
    return HttpResponse.json({ application: { ...orders, id: "a2", name: "New app", clientId: "new-client" }, clientSecret: "s3cret-once" }, { status: 201 });
  }),
  http.post(`${base}/a1\\:deactivate`, async ({ request }) => {
    await record(request);
    items = [{ ...orders, status: "Disabled" }];
    return HttpResponse.json(items[0]!);
  }),
  http.post(`${base}/a1/credentials`, async ({ request }) => {
    await record(request);
    return HttpResponse.json({ id: "c2", kind: "secret", state: "Active", secret: "rotated-once" }, { status: 201 });
  }),
);

beforeAll(() => server.listen());
beforeEach(() => {
  items = [orders];
  posts.length = 0;
});
afterEach(() => {
  cleanup();
  server.resetHandlers();
});
afterAll(() => server.close());

function show(props: Partial<ApplicationsScreenProps> = {}) {
  return render(<ApplicationsScreen organizationId="t-1" getCsrfToken={() => "tok"} canCreate canUpdate canRotate {...props} />);
}

async function confirm(name: string) {
  const dialog = await screen.findByRole("alertdialog");
  await userEvent.type(within(dialog).getByRole("textbox"), "Orders");
  await userEvent.click(within(dialog).getByRole("button", { name }));
}

describe("applications [FR=FR-CON-004]", () => {
  it("lists the applications of the organization and passes axe", async () => {
    const view = show();
    expect(await screen.findByText("orders-client")).toBeTruthy();
    expect((await axe.run(view.container, { rules: { "color-contrast": { enabled: false } } })).violations).toEqual([]);
  });

  it("registers an application and shows its secret once", async () => {
    show();
    await screen.findByText("orders-client");
    await userEvent.click(screen.getByRole("button", { name: "New application" }));
    await userEvent.type(screen.getByLabelText("Name"), "New app");
    await userEvent.type(screen.getByLabelText("Redirect URIs (one per line)"), "https://new.example/cb\n\nhttps://new.example/two");
    await userEvent.click(screen.getByRole("button", { name: "Register application" }));

    expect(await screen.findByText("s3cret-once")).toBeTruthy();
    expect(posts[0]).toMatchObject({ csrf: "tok", body: { name: "New app", type: "web", redirectUris: ["https://new.example/cb", "https://new.example/two"], scopes: ["openid", "profile"], firstParty: false, consentMode: "required" } });
    await userEvent.click(screen.getByRole("button", { name: "I have saved the secret" }));
    expect(screen.queryByText("s3cret-once")).toBeNull();
  });

  it("shows what the server refused", async () => {
    server.use(http.post(base, () => HttpResponse.json({ status: 422, code: "application.redirect_uri_required", title: "A redirect URI is required.", correlationId: "corr-1" }, { status: 422 })));
    show();
    await screen.findByText("orders-client");
    await userEvent.click(screen.getByRole("button", { name: "New application" }));
    await userEvent.type(screen.getByLabelText("Name"), "x");
    await userEvent.click(screen.getByRole("button", { name: "Register application" }));
    const alert = await screen.findByRole("alert");
    expect(alert.textContent).toContain("A redirect URI is required.");
    expect(alert.textContent).toContain("corr-1");
  });

  it("deactivates only after the name is typed", async () => {
    show();
    await screen.findByText("orders-client");
    await userEvent.click(screen.getByRole("button", { name: "Deactivate Orders" }));
    expect(posts).toHaveLength(0);
    await confirm("Deactivate");
    expect(await screen.findByText("Disabled")).toBeTruthy();
  });

  it("rotates the secret, asking to sign in again when the server requires it", async () => {
    const reauthenticate = vi.fn(async () => undefined);
    show({ reauthenticate });
    await screen.findByText("orders-client");
    await userEvent.click(screen.getByRole("button", { name: "New secret for Orders" }));
    await confirm("Create new secret");
    expect(await screen.findByText("rotated-once")).toBeTruthy();
    expect(posts[0]).toMatchObject({ body: { overlapHours: 24 } });
    expect(reauthenticate).not.toHaveBeenCalled();

    server.use(http.post(`${base}/a1/credentials`, () => HttpResponse.json({ status: 403, code: "auth.step_up_required", title: "Sign in again." }, { status: 403 })));
    await userEvent.click(screen.getByRole("button", { name: "New secret for Orders" }));
    await confirm("Create new secret");
    await waitFor(() => expect(reauthenticate).toHaveBeenCalled());
  });

  it("deletes a disabled application after the name is typed [FR=FR-APP-001]", async () => {
    items = [{ ...orders, status: "Disabled" }];
    server.use(
      http.delete(`${base}/a1`, async ({ request }) => {
        await record(request);
        items = [];
        return new HttpResponse(null, { status: 204 });
      }),
    );
    show({ canDelete: true });
    await screen.findByText("orders-client");
    await userEvent.click(screen.getByRole("button", { name: "Delete Orders" }));
    expect(posts).toHaveLength(0);
    await confirm("Delete");
    await waitFor(() => expect(screen.queryByText("orders-client")).toBeNull());
    expect(posts[0]).toMatchObject({ csrf: "tok" });
    expect(screen.queryByRole("alert")).toBeNull();
  });

  it("offers delete only for a disabled application and with the permission [FR=FR-APP-001]", async () => {
    show({ canDelete: true });
    await screen.findByText("orders-client");
    expect(screen.queryByRole("button", { name: "Delete Orders" })).toBeNull();
    cleanup();
    items = [{ ...orders, status: "Disabled" }];
    show();
    await screen.findByText("orders-client");
    expect(screen.queryByRole("button", { name: "Delete Orders" })).toBeNull();
  });

  it("offers no action without its permission", async () => {
    show({ canCreate: false, canUpdate: false, canRotate: false });
    await screen.findByText("orders-client");
    expect(screen.queryAllByRole("button")).toHaveLength(0);
  });
});
