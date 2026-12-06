// Signing keys (FR-CON-004, spec 006): list, rotate, revoke with a reason.
import axe from "axe-core";
import { cleanup, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it } from "vitest";
import { KeysScreen } from "../src/screens/KeysScreen.js";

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
});
