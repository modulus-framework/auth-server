// Audit log screen (FR-CON-004, spec 015): search newest first, filters, details of a record, integrity check.
import axe from "axe-core";
import { cleanup, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it } from "vitest";
import { AuditScreen } from "../src/features/audit/AuditScreen.js";

const base = "*/bff/api/organizations/t-1/audit-events";
const record = { id: "e1", occurredAt: "2026-12-03T10:00:00Z", actorType: "user", actorId: "u1", action: "user.suspend", targetType: "user", targetId: "u2", outcome: "success", correlationId: "corr-1", data: { reason: "left" }, hash: "ab", prevHash: "cd" };
const searches: URLSearchParams[] = [];
let verification = { verified: true, from: "2026-12-01T00:00:00Z", to: "2026-12-03T00:00:00Z", eventsChecked: 12, anchorMatch: true } as Record<string, unknown>;

const server = setupServer(
  http.get(base, ({ request }) => {
    const query = new URL(request.url).searchParams;
    searches.push(query);
    return HttpResponse.json(query.has("cursor") ? { items: [{ ...record, id: "e2", action: "user.create" }], nextCursor: null } : { items: [record], nextCursor: "next" });
  }),
  http.post("*/bff/api/audit\\:verify", () => HttpResponse.json(verification)),
);

beforeAll(() => server.listen());
beforeEach(() => {
  searches.length = 0;
});
afterEach(() => {
  cleanup();
  server.resetHandlers();
});
afterAll(() => server.close());

const show = (canVerify = true) => render(<AuditScreen organizationId="t-1" getCsrfToken={() => "tok"} canVerify={canVerify} />);

describe("audit log [FR=FR-CON-004]", () => {
  it("lists records, shows older ones and passes axe", async () => {
    const view = show();
    expect(await screen.findByText("user.suspend")).toBeTruthy();
    expect(screen.getByText("corr-1")).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "Show older" }));
    expect(await screen.findByText("user.create")).toBeTruthy();
    expect(screen.getByText("user.suspend")).toBeTruthy();
    expect((await axe.run(view.container, { rules: { "color-contrast": { enabled: false } } })).violations).toEqual([]);
  });

  it("searches with the filters given and only those", async () => {
    show();
    await screen.findByText("user.suspend");
    await userEvent.type(screen.getByLabelText("Action"), "user.create");
    await userEvent.selectOptions(screen.getByLabelText("Outcome"), "denied");
    await userEvent.click(screen.getByRole("button", { name: "Search" }));
    await screen.findByText("user.suspend");
    const last = searches.at(-1)!;
    expect(Object.fromEntries(last)).toEqual({ action: "user.create", outcome: "denied" });
  });

  it("shows what the server refused", async () => {
    server.use(http.get(base, () => HttpResponse.json({ status: 422, code: "audit.filter_invalid", title: "That filter cannot be applied.", correlationId: "corr-9" }, { status: 422 })));
    show();
    expect((await screen.findByRole("alert")).textContent).toContain("That filter cannot be applied.");
  });

  it("says what an integrity check did and did not establish", async () => {
    show();
    await userEvent.click(await screen.findByRole("button", { name: "Check integrity" }));
    expect((await screen.findByRole("status")).textContent).toContain("12 records checked, none altered. An off-host anchor agrees.");

    verification = { ...verification, anchorMatch: false };
    await userEvent.click(screen.getByRole("button", { name: "Check integrity" }));
    expect(await screen.findByText(/No anchor confirms this/)).toBeTruthy();

    verification = { ...verification, verified: false, firstBrokenEventId: "e1" };
    await userEvent.click(screen.getByRole("button", { name: "Check integrity" }));
    expect((await screen.findByRole("alert")).textContent).toContain("The audit log does not verify. First broken record: e1");
  });

  it("offers no integrity check without the permission", async () => {
    show(false);
    await screen.findByText("user.suspend");
    expect(screen.queryByRole("button", { name: "Check integrity" })).toBeNull();
  });
});
