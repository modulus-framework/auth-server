// Platform administrators (FR-CON-004, spec 002): list, invite, resend, change a role and disable against the version listed.
import axe from "axe-core";
import { cleanup, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import { PlatformAdminsScreen } from "../src/features/platform-admins/PlatformAdminsScreen.js";

const base = "*/bff/api/platform/admins";
const calls: { path: string; body: unknown }[] = [];
const record = (status: number) => async ({ request }: { request: Request }) => {
  calls.push({ path: new URL(request.url).pathname.replace("/bff/api/platform/admins", ""), body: await request.json().catch(() => null) });
  return HttpResponse.json({ id: "p2", userRef: "u2", role: "platform-admin", status: "Invited" }, { status });
};

const server = setupServer(
  http.get(base, () =>
    HttpResponse.json({ items: [{ id: "p1", userRef: "u1", role: "platform-owner", status: "Active", version: 4, email: "owner@example.com" }, { id: "p2", userRef: "u2", role: "platform-admin", status: "Invited", version: 1 }], nextCursor: null }),
  ),
  http.patch(`${base}/p1`, async ({ request }) => {
    calls.push({ path: `/p1 ${request.headers.get("if-match")}`, body: await request.json() });
    return HttpResponse.json({ id: "p1", userRef: "u1", role: "platform-admin", status: "Active", version: 5 });
  }),
  http.post(base, record(201)),
  http.post(`${base}/p2/invitation\\:resend`, record(200)),
);

beforeAll(() => server.listen());
beforeEach(() => {
  calls.length = 0;
});
afterEach(() => {
  cleanup();
  server.resetHandlers();
});
afterAll(() => server.close());

const show = (canManage = true, reauthenticate = vi.fn(async () => undefined)) => {
  const view = render(<PlatformAdminsScreen getCsrfToken={() => "tok"} canManage={canManage} reauthenticate={reauthenticate} />);
  return { view, reauthenticate };
};

describe("platform administrators [FR=FR-CON-004]", () => {
  it("lists them by address, or by id without one, and passes axe", async () => {
    const { view } = show();
    expect(await screen.findByText("owner@example.com")).toBeTruthy();
    expect(screen.getByText("u2")).toBeTruthy();
    expect((await axe.run(view.container, { rules: { "color-contrast": { enabled: false } } })).violations).toEqual([]);
  });

  it("invites after the address is typed again, and resends only to the invited", async () => {
    show();
    await userEvent.click(await screen.findByRole("button", { name: "New administrator" }));
    await userEvent.type(await screen.findByLabelText("Email"), "new@example.com");
    await userEvent.selectOptions(screen.getByLabelText("Role"), "platform-auditor");
    await userEvent.click(screen.getByRole("button", { name: "Invite administrator" }));
    const dialog = await screen.findByRole("alertdialog");
    await userEvent.type(within(dialog).getByRole("textbox"), "new@example.com");
    await userEvent.click(within(dialog).getByRole("button", { name: "Invite" }));
    expect(await screen.findByText("Invitation for new@example.com requested.")).toBeTruthy();
    expect(calls[0]).toEqual({ path: "", body: { email: "new@example.com", role: "platform-auditor" } });

    expect(screen.getAllByRole("button", { name: /Resend invitation/ })).toHaveLength(1);
    await userEvent.click(screen.getByRole("button", { name: "Resend invitation to u2" }));
    expect(await screen.findByText("Invitation sent again.")).toBeTruthy();
  });

  it("asks to sign in again when the server requires it", async () => {
    server.use(http.post(`${base}/p2/invitation\\:resend`, () => HttpResponse.json({ status: 403, code: "auth.step_up_required", title: "Sign in again." }, { status: 403 })));
    const { reauthenticate } = show();
    await userEvent.click(await screen.findByRole("button", { name: "Resend invitation to u2" }));
    await vi.waitFor(() => expect(reauthenticate).toHaveBeenCalled());
  });

  it("changes a role and disables only after the address is typed, naming the version", async () => {
    show();
    for (const [act, label, body] of [
      [async () => userEvent.selectOptions(await screen.findByLabelText("Role of owner@example.com"), "platform-admin"), "Change role", { role: "platform-admin" }],
      [async () => userEvent.click(screen.getByRole("button", { name: "Disable owner@example.com" })), "Disable", { status: "Disabled" }],
    ] as const) {
      calls.length = 0;
      await act();
      const dialog = await screen.findByRole("alertdialog");
      expect(calls).toHaveLength(0);
      await userEvent.type(within(dialog).getByRole("textbox"), "owner@example.com");
      await userEvent.click(within(dialog).getByRole("button", { name: label }));
      await vi.waitFor(() => expect(calls[0]).toEqual({ path: '/p1 "4"', body }));
      await screen.findByRole("status");
    }
  });

  it("offers no change without the permission", async () => {
    show(false);
    await screen.findByText("owner@example.com");
    expect(screen.queryAllByRole("button")).toHaveLength(0);
    expect(screen.queryByRole("combobox")).toBeNull();
  });
});
