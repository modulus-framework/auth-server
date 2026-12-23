// Users screen (FR-CON-004, M2): organization-scoped list from
// /admin/v1/organizations/{organizationId}/users — organization id comes from the session, never a body.
// Tag: FR=FR-CON-004
import { cleanup, render, screen } from "@testing-library/react";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, describe, expect, it } from "vitest";
import { UsersScreen } from "../src/features/users/UsersScreen.js";

const organizationId = "01922a3f-0000-7000-8000-000000000001";
const userPage = {
  items: [
    {
      id: "01922a3f-0000-7000-8000-000000000010",
      username: "jdoe",
      status: "Active",
      email: "jane@acme.example",
      displayName: "Jane Doe",
      emailVerified: true,
      createdAt: "2026-11-21T00:00:00Z",
      updatedAt: "2026-11-21T00:00:00Z",
    },
    {
      id: "01922a3f-0000-7000-8000-000000000011",
      username: "jsmith",
      status: "Locked",
      email: "john@acme.example",
      displayName: "John Smith",
      emailVerified: false,
      createdAt: "2026-11-21T00:00:00Z",
      updatedAt: "2026-11-21T00:00:00Z",
    },
  ],
  nextCursor: null,
};

let seenPaths: string[] = [];
const server = setupServer(
  http.get("*/bff/api/organizations/:organizationId/users", ({ request }) => {
    seenPaths.push(new URL(request.url).pathname);
    return HttpResponse.json(userPage);
  }),
);

beforeAll(() => server.listen());
afterEach(() => {
  cleanup();
  seenPaths = [];
  server.resetHandlers();
});
afterAll(() => server.close());

describe("UsersScreen [FR=FR-CON-004]", () => {
  it("lists users of the administered organization (organization id from session, in the path)", async () => {
    render(<UsersScreen getCsrfToken={() => null} organizationId={organizationId} />);
    await screen.findByRole("table");
    await screen.findByRole("row", { name: /Jane Doe/ });
    expect(screen.getByText("jdoe")).toBeTruthy();
    expect(screen.getByText("Locked")).toBeTruthy();
    // Organization isolation: the organization id is in the path, never a request body.
    expect(seenPaths[0]).toBe(`/bff/api/organizations/${organizationId}/users`);
  });

  it("shows an empty state when the organization has no users", async () => {
    server.use(http.get("*/bff/api/organizations/:organizationId/users", () => HttpResponse.json({ items: [], nextCursor: null })));
    render(<UsersScreen getCsrfToken={() => null} organizationId={organizationId} />);
    expect(await screen.findByText(/no users/i)).toBeTruthy();
  });

  it("surfaces problem details with the correlation id on failure", async () => {
    server.use(
      http.get("*/bff/api/organizations/:organizationId/users", () =>
        HttpResponse.json(
          { status: 403, code: "authz.denied", title: "Not allowed", correlationId: "corr-9" },
          { status: 403, headers: { "content-type": "application/problem+json" } },
        ),
      ),
    );
    render(<UsersScreen getCsrfToken={() => null} organizationId={organizationId} />);
    expect((await screen.findByRole("alert")).textContent).toContain("Not allowed");
    expect(screen.getByText("corr-9")).toBeTruthy();
  });
});
