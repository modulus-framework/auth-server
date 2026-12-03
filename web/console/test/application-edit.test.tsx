// Editing an application (FR-CON-004, spec 008): details against the version read, addresses, back-channel sign-out and the MFA requirement.
import axe from "axe-core";
import { cleanup, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it } from "vitest";
import { ApplicationEditor } from "../src/screens/ApplicationEditor.js";

const root = "*/bff/api/organizations/t/applications/a1";
const app = { id: "a1", clientId: "c1", name: "Orders", type: "web", status: "Active", firstParty: false, consentMode: "required", grantTypes: [], allowedScopes: ["openid"], redirectUris: ["https://o.test/cb"], backchannelLogoutUri: null, mfaRequired: false };
const calls: { path: string; body: unknown; ifMatch: string | null }[] = [];
const record = async ({ request }: { request: Request }) => {
  calls.push({ path: new URL(request.url).pathname.split("/a1")[1]!, body: await request.json(), ifMatch: request.headers.get("if-match") });
  return HttpResponse.json(app, { headers: { ETag: '"8"' } });
};
const server = setupServer(
  http.get(root, () => HttpResponse.json(app, { headers: { ETag: '"7"' } })),
  http.patch(root, record),
  http.put(`${root}/redirect-uris`, record),
  http.put(`${root}/post-logout-uris`, record),
  http.put(`${root}/backchannel-logout`, record),
  http.put(`${root}/mfa-policy`, record),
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

describe("editing an application [FR=FR-CON-004]", () => {
  it("saves each part to its own endpoint and passes axe", async () => {
    const view = render(<ApplicationEditor organizationId="t" appId="a1" getCsrfToken={() => "tok"} saved={() => undefined} close={() => undefined} />);
    await screen.findByDisplayValue("Orders");
    expect((await axe.run(view.container, { rules: { "color-contrast": { enabled: false } } })).violations).toEqual([]);
    await userEvent.click(screen.getByRole("button", { name: "Save details" }));
    await screen.findByText("Details saved.");
    await userEvent.click(screen.getByRole("button", { name: "Save redirect URIs" }));
    await screen.findByText("Redirect URIs saved.");
    await userEvent.type(screen.getByLabelText("Back-channel sign-out URL (empty to remove)"), "https://o.test/bc");
    await userEvent.click(screen.getByRole("button", { name: "Save back-channel sign-out" }));
    await screen.findByText("Back-channel sign-out saved.");
    await userEvent.click(screen.getByLabelText("Require multi-factor authentication"));
    await screen.findByText("MFA requirement saved.");
    expect(calls).toEqual([
      { path: "", ifMatch: '"7"', body: { name: "Orders", scopes: ["openid"], firstParty: false, consentMode: "required" } },
      { path: "/redirect-uris", ifMatch: null, body: { values: ["https://o.test/cb"] } },
      { path: "/backchannel-logout", ifMatch: null, body: { uri: "https://o.test/bc", sessionRequired: false } },
      { path: "/mfa-policy", ifMatch: null, body: { required: true } },
    ]);
  });

  it("does not replace the post-logout addresses with nothing by accident", async () => {
    render(<ApplicationEditor organizationId="t" appId="a1" getCsrfToken={() => "tok"} saved={() => undefined} close={() => undefined} />);
    await screen.findByDisplayValue("Orders");
    await userEvent.click(screen.getByRole("button", { name: "Replace post-logout URIs" }));
    expect(calls).toEqual([]);
  });
});
