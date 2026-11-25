// Tests for the shared fetch client middleware (FR-CON-005/006, FR-ACC-005).
// Tag: FR=FR-CON-005
import { describe, expect, it, vi } from "vitest";
import { createBffClient, type CsrfProvider } from "../src/api/index.js";

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json" } });
}

/** The wrapped fetch passes a single Request to the underlying fetch. */
function firstRequest(fetchMock: ReturnType<typeof vi.fn>): Request {
  return fetchMock.mock.calls[0]![0] as Request;
}

function headerMap(fetchMock: ReturnType<typeof vi.fn>): Headers {
  return firstRequest(fetchMock).headers;
}

describe("createBffClient middleware [FR=FR-CON-005]", () => {
  it("attaches the X-CSRF-Token header from the csrf provider on state-changing calls", async () => {
    const csrf: CsrfProvider = () => "tok-123";
    const fetchMock = vi.fn(async () => jsonResponse({ ok: true }));
    const client = createBffClient({ baseUrl: "https://auth.localhost", fetch: fetchMock as typeof fetch, getCsrfToken: csrf });
    await client.POST("/bff/api/organizations" as never);
    expect(headerMap(fetchMock).get("X-CSRF-Token")).toBe("tok-123");
  });

  it("does not attach CSRF to read-only calls (GET)", async () => {
    const csrf: CsrfProvider = () => "tok-123";
    const fetchMock = vi.fn(async () => jsonResponse({ ok: true }));
    const client = createBffClient({ baseUrl: "https://auth.localhost", fetch: fetchMock as typeof fetch, getCsrfToken: csrf });
    await client.GET("/bff/user" as never);
    expect(headerMap(fetchMock).has("X-CSRF-Token")).toBe(false);
  });

  it("attaches If-Match when provided and Idempotency-Key on POST", async () => {
    const csrf: CsrfProvider = () => null;
    const fetchMock = vi.fn(async () => jsonResponse({ ok: true }));
    const client = createBffClient({ baseUrl: "https://auth.localhost", fetch: fetchMock as typeof fetch, getCsrfToken: csrf });
    await client.POST("/bff/api/organizations" as never, {
      headers: { "If-Match": '"etag-1"' } as never,
      idempotencyKey: "uuid-1",
    } as never);
    const headers = headerMap(fetchMock);
    expect(headers.get("If-Match")).toBe('"etag-1"');
    expect(headers.get("Idempotency-Key")).toBe("uuid-1");
  });

  it("does not attach CSRF when the provider has no token", async () => {
    const csrf: CsrfProvider = () => null;
    const fetchMock = vi.fn(async () => jsonResponse({ ok: true }));
    const client = createBffClient({ baseUrl: "https://auth.localhost", fetch: fetchMock as typeof fetch, getCsrfToken: csrf });
    await client.GET("/bff/user" as never);
    expect(headerMap(fetchMock).has("X-CSRF-Token")).toBe(false);
  });

  it("sends credentials: same-origin only (cookies, never cross-origin)", async () => {
    const csrf: CsrfProvider = () => null;
    const fetchMock = vi.fn(async () => jsonResponse({ ok: true }));
    const client = createBffClient({ baseUrl: "https://auth.localhost", fetch: fetchMock as typeof fetch, getCsrfToken: csrf });
    await client.GET("/bff/user" as never);
    expect(firstRequest(fetchMock).credentials).toBe("same-origin");
  });
});
