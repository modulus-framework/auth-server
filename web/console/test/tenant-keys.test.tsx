// A platform owner looks at another organization's keys and revokes one (spec 006 FR-KEY-004, AS-KEY-21).
import { cleanup, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, describe, expect, it } from "vitest";
import { OrganizationsScreen } from "../src/features/organizations/OrganizationsScreen.js";

const org = (id: string, slug: string, name: string) => ({
  id, slug, name, status: "Active", primaryHostname: `${slug}.auth.localhost`, issuer: `https://${slug}.auth.localhost`, settingsVersion: 1, createdAt: "2026-11-21T00:00:00Z", updatedAt: "2026-11-21T00:00:00Z",
});
const key = (kid: string, state: string) => ({ kid, purpose: "signing", algorithm: "ES256", state, createdAt: "2026-12-01T00:00:00Z", revokedAt: state === "Revoked" ? "2026-12-05T00:00:00Z" : null });
const revokes: unknown[] = [];
const server = setupServer(
  http.get("*/bff/api/organizations", () => HttpResponse.json({ items: [org("o1", "acme", "Acme"), org("p0", "platform", "Platform")], nextCursor: null })),
  http.get("*/bff/api/platform/organizations/o1/keys", () => HttpResponse.json({ items: [key("k-active", "Active"), key("k-old", "Revoked")], nextCursor: null })),
  http.post("*/bff/api/organizations/o1/keys/k-active\\:revoke", async ({ request }) => {
    revokes.push(await request.json());
    return HttpResponse.json(key("k-active", "Revoked"));
  }),
);

beforeAll(() => server.listen());
afterEach(() => {
  cleanup();
  server.resetHandlers();
  revokes.length = 0;
});
afterAll(() => server.close());

const show = (capabilities: string[]) => render(<OrganizationsScreen getCsrfToken={() => "tok"} capabilities={capabilities} />);

describe("a tenant's keys for a platform owner [FR=FR-KEY-004] [AS=AS-KEY-21]", () => {
  it("offers the list only with key.read_tenant, and never for the Platform Organization", async () => {
    show(["key.revoke_tenant"]);
    await screen.findByText("Acme");
    expect(screen.queryByRole("button", { name: /^Keys of/ })).toBeNull();
    cleanup();

    show(["key.read_tenant"]);
    await screen.findByText("Acme");
    expect(screen.getByRole("button", { name: "Keys of Acme" })).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Keys of Platform" })).toBeNull();
  });

  it("shows metadata only, and a revoke button only with key.revoke_tenant and only for a key still in use", async () => {
    show(["key.read_tenant"]);
    await userEvent.click(await screen.findByRole("button", { name: "Keys of Acme" }));
    const table = await screen.findByRole("table", { name: "Key versions of Acme" });
    expect(within(table).getByText("k-active")).toBeTruthy();
    expect(within(table).getByText("k-old")).toBeTruthy();
    expect(screen.queryByRole("button", { name: /Revoke key/ })).toBeNull();
    cleanup();

    show(["key.read_tenant", "key.revoke_tenant"]);
    await userEvent.click(await screen.findByRole("button", { name: "Keys of Acme" }));
    await screen.findByRole("table", { name: "Key versions of Acme" });
    expect(screen.getByRole("button", { name: "Revoke key k-active" })).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Revoke key k-old" })).toBeNull();
  });

  it("revokes a key after typing it and giving a reason", async () => {
    show(["key.read_tenant", "key.revoke_tenant"]);
    await userEvent.click(await screen.findByRole("button", { name: "Keys of Acme" }));
    await userEvent.click(await screen.findByRole("button", { name: "Revoke key k-active" }));
    const dialog = await screen.findByRole("alertdialog");
    await userEvent.type(within(dialog).getByRole("textbox", { name: /to confirm/ }), "k-active");
    await userEvent.type(within(dialog).getByLabelText("Reason"), "incident 42");
    await userEvent.click(within(dialog).getByRole("button", { name: "Revoke key" }));
    expect(await screen.findByText("Key k-active revoked.")).toBeTruthy();
    expect(revokes).toEqual([{ reason: "incident 42", signOutEveryone: false }]);
  });

  it("says so, with an error reference, when the platform refuses", async () => {
    server.use(http.get("*/bff/api/platform/organizations/o1/keys", () => HttpResponse.json({ type: "about:blank", title: "You are not allowed to perform this action.", status: 403, code: "authz.denied", correlationId: "c-1" }, { status: 403 })));
    show(["key.read_tenant"]);
    await userEvent.click(await screen.findByRole("button", { name: "Keys of Acme" }));
    expect(await screen.findByText("You are not allowed to perform this action.")).toBeTruthy();
    expect(screen.getByText("c-1")).toBeTruthy();
  });
});
