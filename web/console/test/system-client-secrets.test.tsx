// Replacing a platform-managed client secret (spec 008 FR-APP-009).
import { cleanup, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, describe, expect, it } from "vitest";
import { SystemClientSecrets } from "../src/features/organizations/SystemClientSecrets.js";

const calls: unknown[] = [];
const server = setupServer(
  http.post("*/bff/api/organizations/o1/system-clients/account-portal\\:rotate-secret", async ({ request }) => {
    calls.push(await request.json());
    return HttpResponse.json({ client: "account-portal", previousExpiresAt: null });
  }),
);

beforeAll(() => server.listen());
afterEach(() => {
  cleanup();
  server.resetHandlers();
});
afterAll(() => server.close());

describe("system client secrets [FR=FR-APP-009] [AS=AS-APP-19]", () => {
  it("replaces a leaked secret at once, after confirmation", async () => {
    render(<SystemClientSecrets organization={{ id: "o1", slug: "acme", name: "Acme" }} getCsrfToken={() => "tok"} close={() => undefined} />);
    await userEvent.click(screen.getByRole("checkbox"));
    await userEvent.click(screen.getByRole("button", { name: "Replace Account Portal secret" }));
    const dialog = await screen.findByRole("alertdialog");
    await userEvent.type(within(dialog).getByRole("textbox"), "acme");
    await userEvent.click(within(dialog).getByRole("button", { name: "Replace secret" }));
    expect(await screen.findByText("Account Portal secret replaced.")).toBeTruthy();
    expect(calls).toEqual([{ overlapHours: 0 }]);
  });
});
