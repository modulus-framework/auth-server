// Signing keys (FR-CON-004, spec 006): list, rotate, revoke with a reason.
import axe from "axe-core";
import { cleanup, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it } from "vitest";
import { KeysScreen } from "../src/features/keys/KeysScreen.js";

const base = "*/bff/api/organizations/t-1/keys";
const active = { kid: "k2", purpose: "signing", algorithm: "ES256", state: "Active", activateAt: "2026-12-01T00:00:00Z", retireAt: null };
const old = { kid: "k1", purpose: "signing", algorithm: "ES256", state: "Retired", activateAt: null, retireAt: null };
const calls: { path: string; body: unknown }[] = [];
const record = async ({ request }: { request: Request }) => {
  calls.push({ path: new URL(request.url).pathname.replace("/bff/api/organizations/t-1/", ""), body: await request.json() });
  return HttpResponse.json(active);
};

const server = setupServer(http.get(base, () => HttpResponse.json({ items: [active, old], nextCursor: null })), http.post(`${base}\\:rotate`, record), http.post(`${base}/k2\\:revoke`, record));

beforeAll(() => server.listen());
beforeEach(() => {
  calls.length = 0;
});
afterEach(() => {
  cleanup();
  server.resetHandlers();
});
afterAll(() => server.close());

const show = (may = true, canSignOutAll = false) => render(<KeysScreen organizationId="t-1" getCsrfToken={() => "tok"} canRotate={may} canRevoke={may} canSignOutAll={canSignOutAll} />);
async function confirm(typed: string, label: string, reason?: string) {
  const dialog = await screen.findByRole("alertdialog");
  await userEvent.type(within(dialog).getByRole("textbox", { name: /to confirm/ }), typed);
  if (reason !== undefined) await userEvent.type(within(dialog).getByLabelText("Reason"), reason);
  await userEvent.click(within(dialog).getByRole("button", { name: label }));
}

describe("signing keys [FR=FR-CON-004]", () => {
  it("lists the keys, offers revocation only for keys still trusted, and passes axe", async () => {
    const view = show();
    expect(await screen.findByText("k2")).toBeTruthy();
    expect(screen.getByRole("button", { name: "Revoke k2" })).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Revoke k1" })).toBeNull();
    expect((await axe.run(view.container, { rules: { "color-contrast": { enabled: false } } })).violations).toEqual([]);
  });

  it("rotates after confirmation and revokes with a reason", async () => {
    show();
    await userEvent.click(await screen.findByRole("button", { name: "Rotate signing key" }));
    await confirm("rotate", "Rotate");
    expect(await screen.findByText("A new signing key is active.")).toBeTruthy();
    expect(calls[0]).toEqual({ path: "keys:rotate", body: { purpose: "signing" } });

    await userEvent.click(screen.getByRole("button", { name: "Revoke k2" }));
    await confirm("k2", "Revoke", "leaked");
    expect(await screen.findByText("Key k2 revoked.")).toBeTruthy();
    expect(calls[1]).toEqual({ path: "keys/k2:revoke", body: { reason: "leaked", signOutEveryone: false } });
  });

  it("offers no change without the permission", async () => {
    show(false);
    await screen.findByText("k2");
    expect(screen.queryAllByRole("button")).toHaveLength(0);
  });

  it("offers signing everyone out with a revocation only to someone who may, and sends the choice", async () => {
    show(true, false);
    await userEvent.click(await screen.findByRole("button", { name: "Revoke k2" }));
    expect(within(await screen.findByRole("alertdialog")).queryByRole("checkbox")).toBeNull();
    cleanup();

    show(true, true);
    await userEvent.click(await screen.findByRole("button", { name: "Revoke k2" }));
    const dialog = await screen.findByRole("alertdialog");
    const box = within(dialog).getByRole("checkbox", { name: /sign everyone out/i }) as HTMLInputElement;
    expect(box.checked).toBe(false);
    await userEvent.click(box);
    await userEvent.type(within(dialog).getByRole("textbox", { name: /to confirm/ }), "k2");
    await userEvent.type(within(dialog).getByLabelText("Reason"), "leaked");
    await userEvent.click(within(dialog).getByRole("button", { name: "Revoke" }));
    expect(await screen.findByText("Key k2 revoked.")).toBeTruthy();
    expect(calls[0]).toEqual({ path: "keys/k2:revoke", body: { reason: "leaked", signOutEveryone: true } });
  });

  it("on the platform a revocation only opens a request and says so, then a second owner approves or cancels it by its id [AS=AS-KEY-14] [AS=AS-KEY-15] [AS=AS-KEY-19]", async () => {
    const id = "0b0c2f6e-1111-4222-8333-444455556666";
    server.use(
      http.get(`${base}/revocation-requests`, () => HttpResponse.json({ items: [{ approvalId: id, kid: "k2", requestedBy: "u-1", requestedAt: "2026-12-06T10:00:00Z", expiresAt: "2026-12-06T10:15:00Z", signOutEveryone: false }], nextCursor: null })),
      http.post(`${base}/k2\\:revoke`, async ({ request }) => {
        const body = (await request.json()) as { approvalId?: string };
        calls.push({ path: "keys/k2:revoke", body });
        return body.approvalId === undefined
          ? HttpResponse.json({ approvalId: id, kid: "k2", requestedAt: "2026-12-06T10:00:00Z", expiresAt: "2026-12-06T10:15:00Z" }, { status: 202 })
          : HttpResponse.json(active);
      }),
      http.delete(`${base}/k2/revocation-requests/${id}`, () => {
        calls.push({ path: "cancel", body: null });
        return new HttpResponse(null, { status: 204 });
      }),
    );
    render(<KeysScreen organizationId="t-1" getCsrfToken={() => "tok"} canRotate canRevoke platform />);

    await userEvent.click(await screen.findByRole("button", { name: "Revoke k2" }));
    await confirm("k2", "Revoke", "exposed");
    const notice = await screen.findByRole("status");
    expect(notice.textContent).toContain(id);
    expect(notice.textContent).toContain("nothing is revoked yet");
    expect(screen.queryByText("Key k2 revoked.")).toBeNull();

    // The open request is listed and one click fills the form (AS-KEY-20).
    await userEvent.click(await screen.findByRole("button", { name: "Use the request for k2" }));
    expect((screen.getByLabelText("Request id") as HTMLInputElement).value).toBe(id);
    expect((screen.getByLabelText("Key") as HTMLSelectElement).value).toBe("k2");
    await userEvent.click(screen.getByRole("button", { name: "Cancel request" }));
    expect(await screen.findByText("The request is cancelled.")).toBeTruthy();
    expect(calls.at(-1)).toEqual({ path: "cancel", body: null });

    await userEvent.click(screen.getByRole("button", { name: "Approve revocation" }));
    await confirm("k2", "Approve");
    expect(await screen.findByText("The key is revoked.")).toBeTruthy();
    expect(calls.at(-1)?.body).toMatchObject({ approvalId: id });
  });

  it("shows the request section only on the platform and only to someone who may revoke", async () => {
    show();
    await screen.findByText("k2");
    expect(screen.queryByText("Requests to revoke a platform key")).toBeNull();
    cleanup();
    const platformView = render(<KeysScreen organizationId="t-1" getCsrfToken={() => "tok"} canRotate canRevoke platform />);
    expect(await screen.findByText("Requests to revoke a platform key")).toBeTruthy();
    expect((await axe.run(platformView.container, { rules: { "color-contrast": { enabled: false } } })).violations).toEqual([]);
    cleanup();
    render(<KeysScreen organizationId="t-1" getCsrfToken={() => "tok"} canRotate canRevoke={false} platform />);
    await screen.findByText("k2");
    expect(screen.queryByText("Requests to revoke a platform key")).toBeNull();
  });
});
