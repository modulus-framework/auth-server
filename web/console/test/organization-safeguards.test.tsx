// Legal hold and owner recovery (FR-CON-004, spec 001 FR-RLM-009, FR-RLM-011): the platform's panel for one organization, and the owners' notice with cancel.
import { cleanup, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it } from "vitest";
import { OrganizationSafeguards, OwnerRecoveryNotice } from "../src/features/organizations/OrganizationSafeguards.js";

const root = "*/bff/api/organizations/o1";
const calls: { path: string; body: unknown }[] = [];
const record = (answer: object, status = 200) => async ({ request }: { request: Request }) => {
  calls.push({ path: new URL(request.url).pathname.replace("/bff/api/organizations/o1/", ""), body: await request.json().catch(() => null) });
  return HttpResponse.json(answer, { status });
};
const recovery = { id: "r1", organizationId: "o1", status: "AwaitingApproval", ownerEmail: "new@acme.example", reason: "owner left", ticketReference: "T-1", approvedBy: [] };

const server = setupServer(
  http.get(`${root}/legal-hold`, () => HttpResponse.json({ held: false })),
  http.put(`${root}/legal-hold`, record({ held: true, reason: "case 7" })),
  http.get(`${root}/owner-recoveries`, () => HttpResponse.json({ items: [recovery] })),
  http.post(`${root}/owner-recoveries`, record(recovery, 201)),
  http.post(`${root}/owner-recoveries/r1\\:approve`, record(recovery)),
  http.get(`${root}/owner-recovery`, () => HttpResponse.json({ id: "r1", status: "Waiting", ownerEmail: "new@acme.example", requestedAt: "2026-12-03T00:00:00Z" })),
  http.post(`${root}/owner-recovery/r1\\:cancel`, record({ id: "r1", status: "Cancelled", requestedAt: "2026-12-03T00:00:00Z" })),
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

const all = ["organization.legal_hold.manage", "organization.owner_recovery.request", "organization.owner_recovery.approve"];
const show = (capabilities = all) => render(<OrganizationSafeguards organization={{ id: "o1", slug: "acme", name: "Acme" }} capabilities={capabilities} getCsrfToken={() => "tok"} close={() => undefined} />);
async function confirm(typed: string, label: string) {
  const dialog = await screen.findByRole("alertdialog");
  await userEvent.type(within(dialog).getByRole("textbox"), typed);
  await userEvent.click(within(dialog).getByRole("button", { name: label }));
}

describe("legal hold and owner recovery [FR=FR-CON-004]", () => {
  it("places a hold with a reason", async () => {
    show();
    await userEvent.type(await screen.findByLabelText("Reason for the hold change"), "case 7");
    await userEvent.click(screen.getByRole("button", { name: "Place legal hold" }));
    await confirm("acme", "Place hold");
    expect(await screen.findByText("Legal hold: case 7")).toBeTruthy();
    expect(calls[0]).toEqual({ path: "legal-hold", body: { reason: "case 7" } });
  });

  it("requests a recovery and approves one", async () => {
    show();
    await userEvent.type(await screen.findByLabelText("New owner's email"), "new@acme.example");
    await userEvent.type(screen.getByLabelText("Why"), "owner left");
    await userEvent.type(screen.getByLabelText("Ticket reference"), "T-1");
    await userEvent.click(screen.getByRole("button", { name: "Request recovery" }));
    await screen.findByText("Recovery requested.");
    await userEvent.click(screen.getByRole("button", { name: "Approve recovery for new@acme.example" }));
    await confirm("acme", "Approve");
    await screen.findByText("Recovery approved.");
    expect(calls.map((c) => c.path)).toEqual(["owner-recoveries", "owner-recoveries/r1:approve"]);
    expect(calls[0]!.body).toEqual({ ownerEmail: "new@acme.example", reason: "owner left", ticketReference: "T-1" });
  });

  it("shows no recovery or hold controls without the permissions", async () => {
    show([]);
    await screen.findByText("No legal hold.");
    expect(screen.queryByRole("button", { name: /hold|recovery/i })).toBeNull();
  });

  it("lets an owner see and cancel an open recovery", async () => {
    render(<OwnerRecoveryNotice organizationId="o1" getCsrfToken={() => "tok"} />);
    expect(await screen.findByText(/new@acme.example/)).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "Cancel this recovery" }));
    await confirm("cancel", "Cancel recovery");
    expect(await screen.findByText("The recovery is cancelled.")).toBeTruthy();
  });

  it("shows nothing when no recovery is open", async () => {
    server.use(http.get(`${root}/owner-recovery`, () => HttpResponse.json({ status: 404, code: "owner_recovery.not_found", title: "None." }, { status: 404 })));
    const view = render(<OwnerRecoveryNotice organizationId="o1" getCsrfToken={() => "tok"} />);
    await new Promise((r) => setTimeout(r, 50));
    expect(view.container.textContent).toBe("");
  });
});
