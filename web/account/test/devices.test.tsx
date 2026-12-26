// FR-ACC-001, FR-SES-009, FR-SES-010: the devices screen lists the person's own devices, recognizes this browser by the key it holds, approves a waiting device
// with a signature by that key after the person confirms, and removes devices. Tag: FR=FR-ACC-001
import { cleanup, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { DevicesScreen } from "../src/DevicesScreen.js";
import { thumbprint } from "../src/deviceKey.js";
import { readDeviceKeys, type StoredDeviceKey } from "../src/deviceStore.js";

vi.mock("../src/deviceStore.js", () => ({ readDeviceKeys: vi.fn() }));

const userId = "0196f000-0000-7000-8000-000000000001";
const laptopId = "11111111-1111-1111-1111-111111111111";
const phoneId = "22222222-2222-2222-2222-222222222222";
const issuer = "https://acme.auth.localhost/";

let held: StoredDeviceKey;
let heldThumbprint: string;

beforeEach(async () => {
  Object.defineProperty(window, "location", { configurable: true, value: { assign: vi.fn(), pathname: "/account/", hash: "#devices", origin: "http://localhost:3000" } });
  const pair = (await crypto.subtle.generateKey({ name: "ECDSA", namedCurve: "P-256" }, false, ["sign", "verify"])) as CryptoKeyPair;
  held = { userId, pair };
  heldThumbprint = await thumbprint(pair.publicKey);
  vi.mocked(readDeviceKeys).mockResolvedValue([held]);
});

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

const device = (id: string, label: string, state: string, keyThumbprint: string) => ({ id, label, state, proofType: "webcrypto-p256", keyThumbprint, requestedAt: "2026-12-26T08:00:00Z" });
const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { "content-type": status < 400 ? "application/json" : "application/problem+json" } });

/** Answers by method and path; records the API calls made. */
function server(devices: () => unknown[], overrides: Record<string, () => Response> = {}) {
  const calls: { method: string; path: string; body: string; csrf: string | null }[] = [];
  vi.stubGlobal("fetch", async (input: RequestInfo | URL, init?: RequestInit) => {
    const request = input instanceof Request ? input : new Request(new URL(String(input), "http://localhost:3000"), init);
    const path = new URL(request.url).pathname;
    if (path === "/.well-known/openid-configuration") return json({ issuer });
    calls.push({ method: request.method, path, body: await request.clone().text(), csrf: request.headers.get("X-CSRF-Token") });
    const override = overrides[`${request.method} ${path}`];
    if (override) return override();
    if (request.method === "GET") return json({ items: devices(), nextCursor: null });
    if (request.method === "DELETE") return new Response(null, { status: 204 });
    if (path.endsWith("/challenges")) return json({ challengeId: "33333333-3333-3333-3333-333333333333", nonce: "n0nce", expiresAt: "2026-12-26T08:01:00Z" });
    return json(device(phoneId, "Phone", "Approved", "other"));
  });
  return calls;
}

const row = async (label: string) => (await screen.findByText(label)).closest("li")!;

describe("Devices screen [FR=FR-ACC-001]", () => {
  it("lists the devices and says which one is this browser", async () => {
    server(() => [device(laptopId, "Laptop", "Approved", heldThumbprint), device(phoneId, "Phone", "Pending", "other")]);
    render(<DevicesScreen getCsrfToken={() => "csrf-1"} />);

    expect(within(await row("Laptop")).getByText("This browser")).toBeTruthy();
    expect(within(await row("Phone")).queryByText("This browser")).toBeNull();
    expect(within(await row("Laptop")).queryByRole("button", { name: /^Approve/ })).toBeNull();
    expect(within(await row("Phone")).getByRole("button", { name: "Approve: Phone" })).toBeTruthy();
  });

  it("signs the challenge with this browser's key for the chosen device, only after the person confirms [FR=FR-SES-009]", async () => {
    let approved = false;
    const calls = server(() => [device(laptopId, "Laptop", "Approved", heldThumbprint), device(phoneId, "Phone", approved ? "Approved" : "Pending", "other")]);
    render(<DevicesScreen getCsrfToken={() => "csrf-1"} />);
    const user = userEvent.setup();

    await user.click(await screen.findByRole("button", { name: "Approve: Phone" }));
    expect(calls.filter((c) => c.method === "POST")).toHaveLength(0);
    approved = true;
    await user.click(screen.getByRole("button", { name: "Yes, approve it" }));

    await screen.findByText("The device was approved.");
    const [challenge, approval] = calls.filter((c) => c.method === "POST");
    expect(challenge).toMatchObject({ path: "/account/bff/api/devices/challenges", csrf: "csrf-1" });
    expect(JSON.parse(challenge!.body)).toEqual({ deviceId: phoneId, approverDeviceId: laptopId });
    expect(approval).toMatchObject({ path: `/account/bff/api/devices/${phoneId}:approve`, csrf: "csrf-1" });
    const body = JSON.parse(approval!.body) as { approverDeviceId: string; challengeId: string; signature: string };
    expect(body).toMatchObject({ approverDeviceId: laptopId, challengeId: "33333333-3333-3333-3333-333333333333" });
    const signature = Uint8Array.from(atob(body.signature.replace(/-/g, "+").replace(/_/g, "/")), (c) => c.charCodeAt(0));
    const message = `synvro-device-proof-v1\napprove\n${issuer}\n${userId}\n${body.challengeId}\nn0nce\n${phoneId}`;
    expect(await crypto.subtle.verify({ name: "ECDSA", hash: "SHA-256" }, held.pair.publicKey, signature, new TextEncoder().encode(message))).toBe(true);
  });

  it("offers no approval from a browser whose key is not an approved device", async () => {
    vi.mocked(readDeviceKeys).mockResolvedValue([]);
    server(() => [device(laptopId, "Laptop", "Approved", heldThumbprint), device(phoneId, "Phone", "Pending", "other")]);
    render(<DevicesScreen getCsrfToken={() => "csrf-1"} />);

    await row("Phone");
    expect(screen.queryByRole("button", { name: /^Approve/ })).toBeNull();
    expect(screen.getByText(/open this page on a device that is already approved/i)).toBeTruthy();
  });

  it("says why when the organization approves by administrator", async () => {
    server(() => [device(laptopId, "Laptop", "Approved", heldThumbprint), device(phoneId, "Phone", "Pending", "other")], {
      "POST /account/bff/api/devices/challenges": () => json({ status: 403, code: "device.approval_mode_forbidden" }, 403),
    });
    render(<DevicesScreen getCsrfToken={() => "csrf-1"} />);
    const user = userEvent.setup();

    await user.click(await screen.findByRole("button", { name: "Approve: Phone" }));
    await user.click(screen.getByRole("button", { name: "Yes, approve it" }));

    expect((await screen.findByRole("alert")).textContent).toMatch(/administrator/i);
  });

  it("removes a device only after the person confirms, warning about the last approved one [FR=FR-SES-010]", async () => {
    let removed = false;
    const calls = server(() => [device(laptopId, "Laptop", removed ? "Revoked" : "Approved", heldThumbprint)]);
    render(<DevicesScreen getCsrfToken={() => "csrf-1"} />);
    const user = userEvent.setup();

    await user.click(await screen.findByRole("button", { name: "Remove: Laptop" }));
    expect(screen.getByText(/only approved device/i)).toBeTruthy();
    expect(screen.getByText(/signed out here/i)).toBeTruthy();
    expect(calls.filter((c) => c.method === "DELETE")).toHaveLength(0);
    removed = true;
    await user.click(screen.getByRole("button", { name: "Yes, remove it" }));

    await screen.findByText("The device was removed.");
    expect(calls.find((c) => c.method === "DELETE")).toMatchObject({ path: `/account/bff/api/devices/${laptopId}`, csrf: "csrf-1" });
    await waitFor(() => expect(screen.queryByRole("button", { name: "Remove: Laptop" })).toBeNull());
  });
});
