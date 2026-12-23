// Email (FR-CON-004, spec 003): SMTP settings, templates (previewed as text, never rendered), deliveries.
import axe from "axe-core";
import { cleanup, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it } from "vitest";
import { NotificationsScreen } from "../src/features/email/NotificationsScreen.js";

const root = "*/bff/api/organizations/t-1";
const calls: { path: string; body: unknown; ifMatch: string | null }[] = [];
const settings = { host: "smtp.acme.example", port: 587, security: "starttls", fromAddress: "no-reply@acme.example", enabled: true, passwordRef: "organizations/t-1/smtp#password", username: "mailer" };
const template = { key: "verification", locale: "en", subject: "Confirm", bodyHtml: "<p>{{link}}</p>", bodyText: null, version: 1, isSystem: true };
const record = (answer: object) => async ({ request }: { request: Request }) => {
  calls.push({ path: new URL(request.url).pathname.replace("/bff/api/organizations/t-1/", ""), body: await request.json(), ifMatch: request.headers.get("if-match") });
  return HttpResponse.json(answer, { headers: { ETag: '"3"' } });
};

const server = setupServer(
  http.get(`${root}/notifications/email`, () => HttpResponse.json(settings, { headers: { ETag: '"2"' } })),
  http.put(`${root}/notifications/email`, record(settings)),
  http.get(`${root}/templates/verification/en`, () => HttpResponse.json(template)),
  http.post(`${root}/templates/verification/en\\:preview`, record({ subject: "Confirm", bodyHtml: "<p>https://x</p>" })),
  http.put(`${root}/templates/verification/en`, record({ ...template, version: 2, isSystem: false })),
  http.get(`${root}/notifications/deliveries`, () => HttpResponse.json({ items: [{ id: "d1", template: "verification", locale: "en", recipientFingerprint: "ab12", status: "Sent", attempts: 1, createdAt: "2026-12-03T00:00:00Z" }], nextCursor: null })),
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

const show = (may = true) => render(<NotificationsScreen organizationId="t-1" getCsrfToken={() => "tok"} canSaveSettings={may} canReadTemplates canSaveTemplates={may} canReadDeliveries />);

describe("email [FR=FR-CON-004]", () => {
  it("saves the settings against the version read and passes axe", async () => {
    const view = show();
    await screen.findByDisplayValue("smtp.acme.example");
    await userEvent.click(await screen.findByRole("tab", { name: "Deliveries" }));
    expect(await screen.findByText("ab12")).toBeTruthy();
    expect((await axe.run(view.container, { rules: { "color-contrast": { enabled: false } } })).violations).toEqual([]);
    await userEvent.click(screen.getByRole("tab", { name: "Mail server" }));
    const again = screen.getByDisplayValue("smtp.acme.example");
    await userEvent.clear(again);
    await userEvent.type(again, "mail.acme.example");
    await userEvent.click(screen.getByRole("button", { name: "Save mail server" }));
    expect(await screen.findByText("Mail server saved.")).toBeTruthy();
    expect(calls[0]).toMatchObject({ ifMatch: '"2"', body: { host: "mail.acme.example", port: 587, passwordRef: settings.passwordRef } });
  });

  it("starts empty when there are none, and saves without a version", async () => {
    server.use(http.get(`${root}/notifications/email`, () => HttpResponse.json({ status: 404, code: "notification.settings_not_found", title: "No settings." }, { status: 404 })));
    show();
    await userEvent.type(await screen.findByLabelText("Server"), "mail.acme.example");
    await userEvent.type(screen.getByLabelText("From address"), "a@acme.example");
    await userEvent.click(screen.getByRole("button", { name: "Save mail server" }));
    await screen.findByText("Mail server saved.");
    expect(calls[0]!.ifMatch).toBeNull();
    expect(screen.queryByRole("alert")).toBeNull();
  });

  it("edits a template and shows the preview as text", async () => {
    const view = show();
    await userEvent.click(await screen.findByRole("tab", { name: "Templates" }));
    await userEvent.click(await screen.findByRole("button", { name: "Open template" }));
    await screen.findByDisplayValue("<p>{{link}}</p>");
    await userEvent.click(screen.getByRole("button", { name: "Preview" }));
    expect(await screen.findByText("<p>https://x</p>")).toBeTruthy();
    expect(view.container.querySelector("pre p")).toBeNull();
    await userEvent.click(screen.getByRole("button", { name: "Save template" }));
    expect(await screen.findByText("Template saved.")).toBeTruthy();
    expect(calls.at(-1)!.ifMatch).toBe('"1"');
  });

  it("offers no save without the permission", async () => {
    show(false);
    await screen.findByDisplayValue("smtp.acme.example");
    expect(screen.queryByRole("button", { name: "Save mail server" })).toBeNull();
  });
});
