// Identity providers screen (FR-CON-004, spec 014 FR-FED-001 and FR-FED-004, AS-FED-01 and AS-FED-06): add, change with If-Match, remove; and a user's linked accounts.
import axe from "axe-core";
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it } from "vitest";
import { IdentityProvidersScreen, type IdentityProvidersScreenProps } from "../src/features/identity-providers/IdentityProvidersScreen.js";
import { UserLinkedAccounts } from "../src/features/users/UserLinkedAccounts.js";

const base = "*/bff/api/organizations/t-1/identity-providers";
const corp = { alias: "corp", displayName: "Corp login", type: "oidc", issuer: "https://idp.example", clientId: "synvro", secretRef: "bao://x", scopes: ["openid", "email"], enabled: true, firstLoginPolicy: "deny" };
const links = "*/bff/api/organizations/t-1/users/u-1/linked-accounts";
const calls: { method: string; ifMatch: string | null; body: unknown }[] = [];

async function record(request: Request) {
  calls.push({ method: request.method, ifMatch: request.headers.get("if-match"), body: await request.json().catch(() => null) });
}

const server = setupServer(
  http.get(base, () => HttpResponse.json({ items: [corp], nextCursor: null })),
  http.get(`${base}/corp`, () => HttpResponse.json(corp, { headers: { ETag: '"3"' } })),
  http.post(base, async ({ request }) => {
    await record(request);
    return HttpResponse.json(corp, { status: 201 });
  }),
  http.get(`${base}/corp/mappers`, () => HttpResponse.json({ mappers: [] })),
  http.put(`${base}/corp/mappers`, async ({ request }) => {
    await record(request);
    return HttpResponse.json({ mappers: [] });
  }),
  http.patch(`${base}/corp`, async ({ request }) => {
    await record(request);
    return HttpResponse.json(corp, { headers: { ETag: '"4"' } });
  }),
  http.get(links, () => HttpResponse.json({ items: [{ id: "l-1", alias: "corp", displayName: "Corp login", subjectHash: "ab", linkedAt: "2026-12-01T10:00:00Z" }], nextCursor: null })),
  http.delete(`${links}/l-1`, () => HttpResponse.json({ status: 409, code: "federation.last_credential", title: "This is the only way to sign in to the account." }, { status: 409 })),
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

function show(props: Partial<IdentityProvidersScreenProps> = {}) {
  return render(<IdentityProvidersScreen organizationId="t-1" getCsrfToken={() => "tok"} canManage {...props} />);
}

describe("identity providers [FR=FR-FED-001] [AS=AS-FED-01]", () => {
  it("lists the providers and passes axe", async () => {
    const view = show();
    expect(await screen.findByText("Corp login")).toBeTruthy();
    expect((await axe.run(view.container, { rules: { "color-contrast": { enabled: false } } })).violations).toEqual([]);
  });

  it("offers no change to a reader", async () => {
    show({ canManage: false });
    await screen.findByText("Corp login");
    expect(screen.queryByRole("button", { name: "New provider" })).toBeNull();
    expect(screen.queryByRole("button", { name: "Manage Corp login" })).toBeNull();
  });

  it("adds a Google provider and shows the address to register there", async () => {
    show();
    await userEvent.click(await screen.findByRole("button", { name: "New provider" }));
    await userEvent.type(screen.getByLabelText("Alias (in the callback address; cannot be changed)"), "google");
    expect(screen.getByText(`${window.location.origin}/auth/federation/google/callback`)).toBeTruthy();
    await userEvent.type(screen.getByLabelText("Client ID"), "abc");
    await userEvent.type(screen.getByLabelText("Client secret"), "shh");
    await userEvent.click(screen.getByRole("button", { name: "Add provider" }));

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0]).toMatchObject({ body: { type: "google", alias: "google", issuer: "https://accounts.google.com", clientSecret: "shh", scopes: ["openid", "profile", "email"] } });
  });

  it("saves with the version it read and sends no secret that was not typed", async () => {
    show();
    await userEvent.click(await screen.findByRole("button", { name: "Manage Corp login" }));
    await userEvent.click(await screen.findByRole("button", { name: "Save provider" }));

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0]?.ifMatch).toBe('"3"');
    expect(calls[0]?.body).not.toHaveProperty("clientSecret");
  });
});

describe("claim mappers [FR=FR-FED-006] [AS=AS-FED-08]", () => {
  it("saves the set of mappers", async () => {
    show();
    await userEvent.click(await screen.findByRole("button", { name: "Manage Corp login" }));
    await userEvent.click(await screen.findByRole("button", { name: "Add mapper" }));
    await userEvent.type(screen.getByLabelText("Claim"), "department");
    await userEvent.type(screen.getByLabelText("Attribute"), "department");
    await userEvent.click(screen.getByRole("button", { name: "Save mappers" }));

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0]).toMatchObject({ method: "PUT", body: { mappers: [{ sourceClaim: "department", targetAttribute: "department", mode: "import" }] } });
  });
});

describe("linked accounts of a user [FR=FR-FED-004] [AS=AS-FED-06]", () => {
  it("says why the only way to sign in cannot be removed", async () => {
    render(<UserLinkedAccounts organizationId="t-1" getCsrfToken={() => "tok"} capabilities={["user.read", "user.update"]} reauthenticate={async () => undefined} refreshSession={async () => undefined} changed={() => undefined} userId="u-1" username="ann" />);
    await userEvent.click(await screen.findByRole("button", { name: "Remove link to Corp login" }));
    await userEvent.type(screen.getByRole("textbox"), "ann");
    await userEvent.click(screen.getByRole("button", { name: "Remove link" }));

    expect(await screen.findByText("This is the only way to sign in to the account.")).toBeTruthy();
  });
});
