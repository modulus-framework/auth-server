// A platform owner signs out everyone in a tenant (spec 011 FR-SES-013, AS-SES-27).
import { cleanup, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, describe, expect, it } from "vitest";
import { OrganizationsScreen } from "../src/features/organizations/OrganizationsScreen.js";

const org = (id: string, slug: string, name: string) => ({
  id, slug, name, status: "Active", primaryHostname: `${slug}.auth.localhost`, issuer: `https://${slug}.auth.localhost`, settingsVersion: 1, createdAt: "2026-11-21T00:00:00Z", updatedAt: "2026-11-21T00:00:00Z",
});
const calls: unknown[] = [];
const server = setupServer(
  http.get("*/bff/api/organizations", () => HttpResponse.json({ items: [org("o1", "acme", "Acme"), org("p0", "platform", "Platform")], nextCursor: null })),
  http.post("*/bff/api/organizations/o1/sessions\:revoke-all", async ({ request }) => {
    calls.push(await request.json());
    return HttpResponse.json({ sessions: 4, tokenFamilies: 2 });
  }),
);

beforeAll(() => server.listen());
afterEach(() => {
  cleanup();
  server.resetHandlers();
  calls.length = 0;
});
afterAll(() => server.close());

const show = (capabilities: string[]) => render(<OrganizationsScreen getCsrfToken={() => "tok"} capabilities={capabilities} />);

describe("sign out a tenant [FR=FR-SES-013] [AS=AS-SES-27]", () => {
  it("offers it only with session.revoke_tenant, and never for the Platform Organization", async () => {
    show([]);
    await screen.findByText("Acme");
    expect(screen.queryByRole("button", { name: /Sign out everyone in/ })).toBeNull();
    cleanup();

    show(["session.revoke_tenant"]);
    await screen.findByText("Acme");
    expect(screen.getByRole("button", { name: "Sign out everyone in Acme" })).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Sign out everyone in Platform" })).toBeNull();
  });

  it("does not say the platform owner is signed out of the tenant they act on", async () => {
    show(["session.revoke_tenant"]);
    await userEvent.click(await screen.findByRole("button", { name: "Sign out everyone in Acme" }));
    expect(screen.getByText(/every person in this organization\./)).toBeTruthy();
    expect(screen.queryByText(/you included/)).toBeNull();
  });

  it("signs the tenant out after typing its name and giving a reason", async () => {
    show(["session.revoke_tenant"]);
    await userEvent.click(await screen.findByRole("button", { name: "Sign out everyone in Acme" }));
    await userEvent.click(screen.getByRole("button", { name: "Sign out everyone" }));
    const dialog = await screen.findByRole("alertdialog");
    await userEvent.type(within(dialog).getByRole("textbox", { name: /to confirm/ }), "Acme");
    await userEvent.type(within(dialog).getByLabelText("Reason"), "incident 42");
    await userEvent.click(within(dialog).getByRole("button", { name: "Sign out everyone" }));
    expect(await screen.findByText("Everyone is signed out: 4 sessions ended.")).toBeTruthy();
    expect(calls).toEqual([{ reason: "incident 42" }]);
  });
});
