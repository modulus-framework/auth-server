// Organization suspend (destructive action): ConfirmDialog with typed confirmation and a
// required reason; step-up on auth.step_up_required; CSRF retry on csrf.invalid.
// Tag: FR=FR-CON-004
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from "vitest";
import { OrganizationsScreen } from "../src/features/organizations/OrganizationsScreen.js";

function organization(slug: string, status: string) {
  return {
    id: `01922a3f-0000-7000-8000-00000000000${slug.length}`,
    slug,
    name: slug.charAt(0).toUpperCase() + slug.slice(1),
    status,
    primaryHostname: `${slug}.auth.localhost`,
    issuer: `https://${slug}.auth.localhost`,
    settingsVersion: 1,
    createdAt: "2026-11-21T00:00:00Z",
    updatedAt: "2026-11-21T00:00:00Z",
  };
}

let suspended = false;
const server = setupServer(
  http.get("*/bff/api/organizations", () =>
    HttpResponse.json({ items: [organization("acme", suspended ? "Suspended" : "Active"), organization("globex", "Provisioning")], nextCursor: null }),
  ),
  http.post(/^.*\/bff\/api\/organizations\/[^/]+:suspend$/, async ({ request }) => {
    const body = (await request.json()) as { reason?: string };
    if (!body.reason) {
      return HttpResponse.json({ status: 422, code: "validation.failed", title: "validation" }, { status: 422 });
    }
    suspended = true;
    return HttpResponse.json(organization("acme", "Suspended"));
  }),
);

beforeAll(() => server.listen());
afterEach(() => {
  cleanup();
  suspended = false;
  server.resetHandlers();
});
afterAll(() => server.close());

const sessionProps = { getCsrfToken: () => null, reauthenticate: vi.fn(async () => undefined), refreshSession: vi.fn(async () => undefined) };

describe("organization suspend [FR=FR-CON-004]", () => {
  it("opens a typed-confirmation dialog and suspends with the given reason", async () => {
    const user = userEvent.setup();
    render(<OrganizationsScreen {...sessionProps} />);
    const row = await screen.findByRole("row", { name: /Acme/ });
    await user.click(within(row).getByRole("button", { name: "Suspend" }));

    const input = screen.getByRole("textbox", { name: /type acme to confirm/i });
    expect((screen.getByRole("button", { name: "Suspend" }) as HTMLButtonElement).disabled).toBe(true);
    fireEvent.change(input, { target: { value: "acme" } });
    const reason = screen.getByLabelText("Reason");
    fireEvent.change(reason, { target: { value: "Contract ended" } });
    await user.click(screen.getByRole("button", { name: "Suspend" }));

    await waitFor(() => expect(screen.getByRole("row", { name: /Acme/ }).textContent).toContain("Suspended"));
  });

  it("keeps the confirm disabled without a reason (API requires reason)", async () => {
    const user = userEvent.setup();
    render(<OrganizationsScreen {...sessionProps} />);
    const row = await screen.findByRole("row", { name: /Acme/ });
    await user.click(within(row).getByRole("button", { name: "Suspend" }));
    fireEvent.change(screen.getByRole("textbox", { name: /type acme to confirm/i }), { target: { value: "acme" } });
    // Reason empty: confirm stays disabled.
    expect((screen.getByRole("button", { name: "Suspend" }) as HTMLButtonElement).disabled).toBe(true);
    fireEvent.change(screen.getByLabelText("Reason"), { target: { value: "Maintenance" } });
    expect((screen.getByRole("button", { name: "Suspend" }) as HTMLButtonElement).disabled).toBe(false);
  });

  it("re-authenticates and retries once on auth.step_up_required", async () => {
    server.use(
      http.post(/^.*\/bff\/api\/organizations\/[^/]+:suspend$/, async ({ request }) => {
        const body = (await request.json()) as { reason?: string };
        if (!body.reason) {
          return HttpResponse.json({ status: 422, code: "validation.failed" }, { status: 422 });
        }
        if ((body.reason ?? "") !== "second") {
          return HttpResponse.json({ status: 403, code: "auth.step_up_required" }, { status: 403 });
        }
        suspended = true;
        return HttpResponse.json(organization("acme", "Suspended"));
      }),
    );
    const reauthenticate = vi.fn(async () => undefined);
    const user = userEvent.setup();
    render(<OrganizationsScreen {...sessionProps} reauthenticate={reauthenticate} />);
    const row = await screen.findByRole("row", { name: /Acme/ });
    await user.click(within(row).getByRole("button", { name: "Suspend" }));
    fireEvent.change(screen.getByRole("textbox", { name: /type acme to confirm/i }), { target: { value: "acme" } });
    fireEvent.change(screen.getByLabelText("Reason"), { target: { value: "first" } });
    await user.click(screen.getByRole("button", { name: "Suspend" }));

    await waitFor(() => expect(reauthenticate).toHaveBeenCalledTimes(1));
    fireEvent.change(screen.getByLabelText("Reason"), { target: { value: "second" } });
    await user.click(screen.getByRole("button", { name: "Suspend" }));
    await waitFor(() => expect(screen.getByRole("row", { name: /Acme/ }).textContent).toContain("Suspended"));
  });

  it("refreshes the session and retries once on csrf.invalid", async () => {
    server.use(
      http.post(/^.*\/bff\/api\/organizations\/[^/]+:suspend$/, async ({ request }) => {
        const body = (await request.json()) as { reason?: string };
        if ((body.reason ?? "") !== "after-csrf") {
          return HttpResponse.json({ status: 403, code: "csrf.invalid" }, { status: 403 });
        }
        suspended = true;
        return HttpResponse.json(organization("acme", "Suspended"));
      }),
    );
    const refreshSession = vi.fn(async () => undefined);
    const user = userEvent.setup();
    render(<OrganizationsScreen {...sessionProps} refreshSession={refreshSession} />);
    const row = await screen.findByRole("row", { name: /Acme/ });
    await user.click(within(row).getByRole("button", { name: "Suspend" }));
    fireEvent.change(screen.getByRole("textbox", { name: /type acme to confirm/i }), { target: { value: "acme" } });
    fireEvent.change(screen.getByLabelText("Reason"), { target: { value: "before-csrf" } });
    await user.click(screen.getByRole("button", { name: "Suspend" }));

    await waitFor(() => expect(refreshSession).toHaveBeenCalledTimes(1));
    fireEvent.change(screen.getByLabelText("Reason"), { target: { value: "after-csrf" } });
    await user.click(screen.getByRole("button", { name: "Suspend" }));
    await waitFor(() => expect(screen.getByRole("row", { name: /Acme/ }).textContent).toContain("Suspended"));
  });
});
