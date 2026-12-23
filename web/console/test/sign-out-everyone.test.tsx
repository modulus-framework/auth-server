// Sign out everyone (FR-SES-013, AS-SES-24): typed confirmation, a reason, step-up.
import { cleanup, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from "vitest";
import { SignOutEveryone } from "../src/features/settings/SignOutEveryone.js";

const bodies: unknown[] = [];
let refuse = false;
const server = setupServer(
  http.post("*/bff/api/organizations/t-1/sessions\\:revoke-all", async ({ request }) => {
    if (refuse) {
      refuse = false;
      return HttpResponse.json({ status: 403, code: "auth.step_up_required", title: "Sign in again" }, { status: 403 });
    }
    bodies.push(await request.json());
    return HttpResponse.json({ sessions: 7, tokenFamilies: 9 });
  }),
);
beforeAll(() => server.listen());
afterEach(() => {
  cleanup();
  bodies.length = 0;
});
afterAll(() => server.close());

describe("sign out everyone [FR=FR-SES-013]", () => {
  it("needs the name typed and a reason, and signs in again when the server asks", async () => {
    const reauthenticate = vi.fn(async () => undefined);
    render(<SignOutEveryone organizationId="t-1" organizationName="Acme" getCsrfToken={() => "tok"} refreshSession={async () => undefined} reauthenticate={reauthenticate} />);
    refuse = true;
    await userEvent.click(screen.getByRole("button", { name: "Sign out everyone" }));
    const dialog = await screen.findByRole("alertdialog");
    await userEvent.type(within(dialog).getByRole("textbox", { name: /to confirm/ }), "Acme");
    await userEvent.type(within(dialog).getByLabelText("Reason"), "laptop stolen");
    await userEvent.click(within(dialog).getByRole("button", { name: "Sign out everyone" }));

    expect(await screen.findByText("Everyone is signed out: 7 sessions ended.")).toBeTruthy();
    expect(reauthenticate).toHaveBeenCalledTimes(1);
    expect(bodies).toEqual([{ reason: "laptop stolen" }]);
  });
});
