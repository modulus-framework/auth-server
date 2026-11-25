// A11y gate (NFR-A11Y-001, FR-CON-005): axe-core runs on every screen in tests;
// any violation fails the build. WCAG 2.2 AA.
import axe from "axe-core";
import { cleanup, render, screen } from "@testing-library/react";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, describe, expect, it } from "vitest";
import { App } from "../src/App.js";
import { ConfirmDialog } from "../src/components/ConfirmDialog.js";

const server = setupServer(
  http.get("*/bff/user", () =>
    HttpResponse.json({
      authenticated: true,
      displayName: "Mock Admin",
      organization: "r-1",
      csrfToken: "tok",
    }),
  ),
  http.get("*/bff/api/me/capabilities", () =>
    HttpResponse.json({ platform: ["platform.stats.read", "organization.read"], organizations: [{ organizationId: "r-1", roles: [], permissions: ["user.read"] }] }),
  ),
  http.get("*/bff/api/organizations/r-1", () => HttpResponse.json({ id: "r-1", name: "Platform" })),
  http.get("*/bff/api/platform/stats", () =>
    HttpResponse.json({ organizations: 3, activeUsers: 120 }, { headers: { "content-type": "application/json" } }),
  ),
  http.get("*/bff/api/organizations", () => HttpResponse.json({ items: [], nextCursor: null })),
);

beforeAll(() => server.listen());
afterEach(() => {
  cleanup();
  server.resetHandlers();
});
afterAll(() => server.close());

async function expectNoViolations(container: HTMLElement): Promise<void> {
  const results = await axe.run(container, {
    runOnly: { type: "tag", values: ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"] },
  });
  const summary = results.violations
    .map((v) => `${v.id}: ${v.nodes.map((n) => n.failureSummary).join("; ")}`)
    .join("\n");
  expect(summary, `axe violations:\n${summary}`).toBe("");
}

describe("axe-core a11y gate [FR=FR-CON-005]", () => {
  it("console shell renders without WCAG 2.x violations", async () => {
    const { container } = render(<App />);
    await screen.findByRole("navigation", { name: "Primary" });
    await expectNoViolations(container);
  });

  it("confirm dialog renders without WCAG 2.x violations", async () => {
    const { container } = render(
      <ConfirmDialog
        open={true}
        onOpenChange={() => {}}
        title="Delete organization"
        body="This cannot be undone."
        confirmationText="DELETE"
        confirmLabel="Delete"
        onConfirm={() => {}}
      />,
    );
    await expectNoViolations(container);
  });
});
