// Account Portal, linked accounts (spec 014 FR-FED-004, AS-FED-06).
import axe from "axe-core";
import { cleanup, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it } from "vitest";
import { LinkedAccountsScreen } from "../src/LinkedAccountsScreen.js";

const base = "*/account/bff/api/linked-accounts";
const link = { id: "l-1", alias: "corp", displayName: "Corp login", subjectHash: "ab", linkedAt: "2026-12-01T10:00:00Z" };
let items = [link];

const server = setupServer(
  http.get(base, () => HttpResponse.json({ items, nextCursor: null })),
  http.delete(`${base}/l-1`, () => {
    items = [];
    return new HttpResponse(null, { status: 204 });
  }),
);

beforeAll(() => server.listen());
beforeEach(() => {
  items = [link];
});
afterEach(() => {
  cleanup();
  server.resetHandlers();
});
afterAll(() => server.close());

describe("linked accounts [FR=FR-FED-004] [AS=AS-FED-06]", () => {
  it("lists, removes and passes axe", async () => {
    const view = render(<LinkedAccountsScreen getCsrfToken={() => "tok"} />);
    expect(await screen.findByText("Corp login")).toBeTruthy();
    expect((await axe.run(view.container, { rules: { "color-contrast": { enabled: false } } })).violations).toEqual([]);

    await userEvent.click(screen.getByRole("button", { name: "Remove: Corp login" }));

    expect(await screen.findByText("The linked account was removed.")).toBeTruthy();
    expect(screen.getByText("No linked accounts.")).toBeTruthy();
  });

  it("says why the only way to sign in cannot be removed", async () => {
    server.use(http.delete(`${base}/l-1`, () => HttpResponse.json({ status: 409, code: "federation.last_credential", title: "x" }, { status: 409 })));
    render(<LinkedAccountsScreen getCsrfToken={() => "tok"} />);
    await userEvent.click(await screen.findByRole("button", { name: "Remove: Corp login" }));

    expect(await screen.findByText("This is the only way to sign in to your account. Set a password first.")).toBeTruthy();
  });
});
