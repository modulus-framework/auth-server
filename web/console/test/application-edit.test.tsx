// Editing an application (FR-CON-004, spec 008): details against the version read, addresses, back-channel sign-out and the MFA requirement.
import axe from "axe-core";
import { cleanup, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it } from "vitest";
import { ApplicationEditor } from "../src/features/applications/ApplicationEditor.js";

const root = "*/bff/api/organizations/t/applications/a1";
const app = { id: "a1", clientId: "c1", name: "Orders", type: "web", status: "Active", firstParty: false, consentMode: "required", grantTypes: [], allowedScopes: ["openid"], redirectUris: ["https://o.test/cb"], allowedOrigins: ["https://o.test", "http://localhost:3000"], backchannelLogoutUri: null, mfaRequired: false, postLogoutUris: ["https://o.test/bye"], backchannelLogoutSessionRequired: true, assignmentRequired: false, requirePkce: true, idTokenSigningAlg: "ES256", tokenLifetimes: { accessTokenMinutes: 5, idTokenMinutes: null, refreshTokenMinutes: null } };
const tab = async (name: string) => userEvent.click(await screen.findByRole("tab", { name }));
const calls: { path: string; body: unknown; ifMatch: string | null }[] = [];
const record = async ({ request }: { request: Request }) => {
  calls.push({ path: new URL(request.url).pathname.split("/a1")[1]!, body: await request.json(), ifMatch: request.headers.get("if-match") });
  return HttpResponse.json(app, { headers: { ETag: '"8"' } });
};
const server = setupServer(
  http.get(`${root}/credentials`, () => HttpResponse.json([{ id: "c-1", kind: "secret", state: "Active", createdAt: "2026-12-01T00:00:00Z", expiresAt: null }])),
  http.post(`${root}/credentials/c-1\\:rotate`, async () => HttpResponse.json({ id: "c-2", kind: "secret", state: "Active", secret: "shown-once" })),
  http.post(`${root}/credentials/c-1\\:revoke`, () => HttpResponse.json({ id: "c-1", kind: "secret", state: "Revoked" })),
  http.get(root, () => HttpResponse.json(app, { headers: { ETag: '"7"' } })),
  http.patch(root, record),
  http.put(`${root}/redirect-uris`, record),
  http.put(`${root}/post-logout-uris`, record),
  http.put(`${root}/origins`, record),
  http.put(`${root}/backchannel-logout`, record),
  http.put(`${root}/mfa-policy`, record),
  http.put(`${root}/jwks-uri`, record),
  http.put(`${root}/assignment-policy`, record),
  http.put(`${root}/token-policy`, record),
  http.post(`${root}/keys`, record),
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
    const view = render(<ApplicationEditor organizationId="t" appId="a1" getCsrfToken={() => "tok"} saved={() => undefined} />);
    await screen.findByDisplayValue("Orders");
    expect((await axe.run(view.container, { rules: { "color-contrast": { enabled: false } } })).violations).toEqual([]);
    await userEvent.click(screen.getByRole("button", { name: "Save details" }));
    await screen.findByText("Details saved.");
    await tab("URLs");
    await userEvent.click(screen.getByRole("button", { name: "Save redirect URIs" }));
    await screen.findByText("Redirect URIs saved.");
    await tab("Sign-out");
    await userEvent.type(screen.getByLabelText("Back-channel sign-out URL (empty to remove)"), "https://o.test/bc");
    await userEvent.click(screen.getByRole("button", { name: "Save back-channel sign-out" }));
    await screen.findByText("Back-channel sign-out saved.");
    await tab("Access");
    await userEvent.click(screen.getByLabelText("Require multi-factor authentication"));
    await screen.findByText("MFA requirement saved.");
    expect(calls).toEqual([
      { path: "", ifMatch: '"7"', body: { name: "Orders", scopes: ["openid"], firstParty: false, consentMode: "required", idTokenSigningAlg: "ES256", requirePkce: true } },
      { path: "/redirect-uris", ifMatch: null, body: { values: ["https://o.test/cb"] } },
      { path: "/backchannel-logout", ifMatch: null, body: { uri: "https://o.test/bc", sessionRequired: true } },
      { path: "/mfa-policy", ifMatch: null, body: { required: true } },
    ]);
  });

  it("registers a pasted public key, and says when it is not one [AS=AS-APP-41]", async () => {
    render(<ApplicationEditor organizationId="t" appId="a1" getCsrfToken={() => "tok"} saved={() => undefined} canRotate />);
    await tab("Credentials");
    const field = screen.getByLabelText(/Public key \(JWK\)/);
    await userEvent.type(field, "nonsense");
    await userEvent.click(screen.getByRole("button", { name: "Add key" }));
    await screen.findByText("That is not a JSON Web Key.");
    await userEvent.clear(field);
    await userEvent.type(field, '{{"kty":"EC"}');
    await userEvent.click(screen.getByRole("button", { name: "Add key" }));
    await screen.findByText("Key added.");
    expect(calls).toEqual([{ path: "/keys", ifMatch: null, body: { jwk: { kty: "EC" } } }]);
  });

  it("saves the address of a published key set, and an empty one removes it [AS=AS-APP-43]", async () => {
    render(<ApplicationEditor organizationId="t" appId="a1" getCsrfToken={() => "tok"} saved={() => undefined} canRotate />);
    await tab("Credentials");
    const field = screen.getByLabelText("Key set address (JWKS URI)");
    await userEvent.type(field, "https://client.example/jwks");
    await userEvent.click(screen.getByRole("button", { name: "Save key address" }));
    await screen.findByText("Key address saved.");
    await userEvent.clear(field);
    await userEvent.click(screen.getByRole("button", { name: "Save key address" }));
    await screen.findByText("Key address removed.");
    expect(calls).toEqual([
      { path: "/jwks-uri", ifMatch: null, body: { jwksUri: "https://client.example/jwks" } },
      { path: "/jwks-uri", ifMatch: null, body: { jwksUri: null } },
    ]);
  });

  it("shows the token lifetimes and sends an empty one as inherited [AS=AS-OID-07]", async () => {
    render(<ApplicationEditor organizationId="t" appId="a1" getCsrfToken={() => "tok"} saved={() => undefined} />);
    await tab("Access");
    expect((screen.getByLabelText("Access token lifetime (minutes, 1 to 10)") as HTMLInputElement).value).toBe("5");
    await userEvent.type(screen.getByLabelText("Refresh token lifetime (minutes, 60 to 43200)"), "120");
    await userEvent.click(screen.getByRole("button", { name: "Save token lifetimes" }));
    await screen.findByText("Token lifetimes saved.");
    expect(calls).toEqual([{ path: "/token-policy", ifMatch: null, body: { accessTokenMinutes: 5, idTokenMinutes: null, refreshTokenMinutes: 120 } }]);
  });

  it("shows the sign-out settings and saves them as shown", async () => {
    render(<ApplicationEditor organizationId="t" appId="a1" getCsrfToken={() => "tok"} saved={() => undefined} />);
    await tab("URLs");
    await screen.findByDisplayValue("https://o.test/bye");
    await tab("Sign-out");
    expect((screen.getByLabelText("The application needs the session id") as HTMLInputElement).checked).toBe(true);
    await tab("URLs");
    await userEvent.click(screen.getByRole("button", { name: "Save post-logout URIs" }));
    await screen.findByText("Post-logout URIs saved.");
    expect(calls).toEqual([{ path: "/post-logout-uris", ifMatch: null, body: { values: ["https://o.test/bye"] } }]);
  });

  it("shows the CORS origins and saves them as shown, one per line [AS=AS-APP-06]", async () => {
    render(<ApplicationEditor organizationId="t" appId="a1" getCsrfToken={() => "tok"} saved={() => undefined} />);
    await tab("URLs");
    const box = (await screen.findByLabelText(/Allowed origins/)) as HTMLTextAreaElement;
    expect(box.value).toBe("https://o.test\nhttp://localhost:3000");
    expect(screen.getByText(/shared by every active application of this organization/i)).toBeDefined();

    await userEvent.clear(box);
    await userEvent.type(box, "https://spa.o.test");
    await userEvent.click(screen.getByRole("button", { name: "Save allowed origins" }));

    await screen.findByText("Allowed origins saved.");
    expect(calls).toEqual([{ path: "/origins", ifMatch: null, body: { values: ["https://spa.o.test"] } }]);
  });

  it("lists credentials, shows a rotated secret once and revokes after confirmation", async () => {
    const secrets: string[] = [];
    render(<ApplicationEditor organizationId="t" appId="a1" getCsrfToken={() => "tok"} canRotate onSecret={(v) => secrets.push(v)} saved={() => undefined} />);
    await tab("Credentials");
    await userEvent.click(await screen.findByRole("button", { name: "Rotate credential created 2026-12-01" }));
    await expect.poll(() => secrets).toEqual(["shown-once"]);
    await userEvent.click(screen.getByRole("button", { name: "Revoke credential created 2026-12-01" }));
    const dialog = await screen.findByRole("alertdialog");
    await userEvent.type(within(dialog).getByRole("textbox"), "Orders");
    await userEvent.click(within(dialog).getByRole("button", { name: "Revoke" }));
    expect(await screen.findByText("Credential revoked.")).toBeTruthy();
  });

  it("saves the PKCE requirement and the ID token signature of a web application [FR=FR-APP-010]", async () => {
    render(<ApplicationEditor organizationId="t" appId="a1" getCsrfToken={() => "tok"} saved={() => undefined} />);
    await screen.findByDisplayValue("Orders");
    await userEvent.click(screen.getByLabelText(/^Require PKCE/));
    await userEvent.selectOptions(screen.getByLabelText("ID token signature"), "RS256");
    await userEvent.click(screen.getByRole("button", { name: "Save details" }));
    await screen.findByText("Details saved.");
    expect(calls).toEqual([{ path: "", ifMatch: '"7"', body: { name: "Orders", scopes: ["openid"], firstParty: false, consentMode: "required", idTokenSigningAlg: "RS256", requirePkce: false } }]);
  });

  it("sets whether only assigned groups may sign in, for those who may assign [FR=FR-APP-004]", async () => {
    render(<ApplicationEditor organizationId="t" appId="a1" getCsrfToken={() => "tok"} canAssign saved={() => undefined} />);
    await tab("Access");
    await userEvent.click(screen.getByLabelText(/Only members of its assigned groups/));
    await screen.findByText("Assignment requirement saved.");
    expect(calls).toEqual([{ path: "/assignment-policy", ifMatch: null, body: { required: true } }]);
    cleanup();
    render(<ApplicationEditor organizationId="t" appId="a1" getCsrfToken={() => "tok"} saved={() => undefined} />);
    await tab("Access");
    expect((screen.getByLabelText(/Only members of its assigned groups/) as HTMLInputElement).disabled).toBe(true);
  });
});
