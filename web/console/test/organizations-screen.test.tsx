// Organizations screen (FR-CON-004, milestone M1): semantic table of organizations from
// /admin/v1/organizations (proxied as /bff/api/organizations), cursor pagination.
// Tag: FR=FR-CON-004
import { cleanup, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, describe, expect, it } from "vitest";
import { OrganizationsScreen } from "../src/features/organizations/OrganizationsScreen.js";

const organizationPage1 = {
  items: [
    {
      id: "01922a3f-0000-7000-8000-000000000001",
      slug: "acme",
      name: "Acme",
      status: "Active",
      primaryHostname: "acme.auth.localhost",
      issuer: "https://acme.auth.localhost",
      settingsVersion: 1,
      createdAt: "2026-11-21T00:00:00Z",
      updatedAt: "2026-11-21T00:00:00Z",
    },
    {
      id: "01922a3f-0000-7000-8000-000000000002",
      slug: "globex",
      name: "Globex",
      status: "Provisioning",
      primaryHostname: "globex.auth.localhost",
      issuer: "https://globex.auth.localhost",
      settingsVersion: 1,
      createdAt: "2026-11-21T00:00:00Z",
      updatedAt: "2026-11-21T00:00:00Z",
    },
  ],
  nextCursor: "cursor-2",
};

const organizationPage2 = {
  items: [
    {
      id: "01922a3f-0000-7000-8000-000000000003",
      slug: "initech",
      name: "Initech",
      status: "Active",
      primaryHostname: "initech.auth.localhost",
      issuer: "https://initech.auth.localhost",
      settingsVersion: 1,
      createdAt: "2026-11-21T00:00:00Z",
      updatedAt: "2026-11-21T00:00:00Z",
    },
  ],
  nextCursor: null,
};

const server = setupServer(
  http.get("*/bff/api/organizations", ({ request }) => {
    const cursor = new URL(request.url).searchParams.get("cursor");
    return HttpResponse.json(cursor === "cursor-2" ? organizationPage2 : organizationPage1);
  }),
);

beforeAll(() => server.listen());
afterEach(() => {
  cleanup();
  server.resetHandlers();
});
afterAll(() => server.close());

describe("OrganizationsScreen [FR=FR-CON-004]", () => {
  it("renders organizations in a semantic table with name, hostname and status", async () => {
    render(<OrganizationsScreen getCsrfToken={() => null} />);
    await screen.findByRole("table");
    await screen.findByRole("row", { name: /Acme/ });
    expect(screen.getByText("acme.auth.localhost")).toBeTruthy();
    await screen.findByRole("row", { name: /Globex/ });
    expect(screen.getByText("Provisioning")).toBeTruthy();
  });

  it("offers no way to suspend the Platform Organization, which the server refuses too (AS-RLM-17)", async () => {
    server.use(
      http.get("*/bff/api/organizations", () =>
        HttpResponse.json({ items: [{ ...organizationPage1.items[0], slug: "platform", name: "Platform" }], nextCursor: null }),
      ),
    );
    render(<OrganizationsScreen getCsrfToken={() => null} />);
    await screen.findByRole("row", { name: /Platform/ });
    expect(screen.queryByRole("button", { name: "Suspend" })).toBeNull();
  });

  it("paginates with the cursor and hides the next button when exhausted", async () => {
    const user = userEvent.setup();
    render(<OrganizationsScreen getCsrfToken={() => null} />);
    const next = await screen.findByRole("button", { name: /next/i });
    await user.click(next);
    await screen.findByRole("row", { name: /Initech/ });
    expect(screen.queryByRole("button", { name: /next/i })).toBeNull();
  });

  it("surfaces problem details with the correlation id on failure", async () => {
    server.use(
      http.get("*/bff/api/organizations", () =>
        HttpResponse.json(
          { status: 503, code: "platform.maintenance", title: "Under maintenance", correlationId: "corr-42" },
          { status: 503, headers: { "content-type": "application/problem+json" } },
        ),
      ),
    );
    render(<OrganizationsScreen getCsrfToken={() => null} />);
    expect((await screen.findByRole("alert")).textContent).toContain("Under maintenance");
    expect(screen.getByText("corr-42")).toBeTruthy();
  });
});
