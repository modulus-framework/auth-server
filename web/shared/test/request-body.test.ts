// Saves must carry their body in every browser (FR-CON-006, FR-CON-005). Firefox has no Request.prototype.body, and a stream as a request body needs HTTP/2 in Chromium,
// so rebuilding a Request must pass the bytes on, not the stream.
import { afterEach, describe, expect, it } from "vitest";
import { createBffClient } from "../src/api/index.js";

const original = Object.getOwnPropertyDescriptor(Request.prototype, "body")!;
afterEach(() => Object.defineProperty(Request.prototype, "body", original));

async function sent(method: "POST" | "PUT"): Promise<{ method: string; text: string }> {
  let seen: Request | undefined;
  const client = createBffClient<Record<string, never>>({
    baseUrl: "http://console.test",
    getCsrfToken: () => "tok",
    fetch: async (input) => {
      seen = input as Request;
      return new Response("{}", { headers: { "content-type": "application/json" } });
    },
  });
  await (client as unknown as Record<string, (path: string, init: unknown) => Promise<unknown>>)[method]!("/thing", { body: { reason: "because" } });
  return { method: seen!.method, text: await seen!.text() };
}

describe("request bodies [FR=FR-CON-006]", () => {
  it.each(["POST", "PUT"] as const)("%s keeps its body in a browser without Request.body", async (method) => {
    Object.defineProperty(Request.prototype, "body", { configurable: true, get: () => undefined });

    expect(await sent(method)).toEqual({ method, text: '{"reason":"because"}' });
  });

  it("hands fetch no stream: a streamed upload fails over HTTP/1.1", async () => {
    const inits: RequestInit[] = [];
    const Real = globalThis.Request;
    globalThis.Request = class extends Real {
      constructor(input: RequestInfo | URL, init?: RequestInit) {
        super(input, init);
        if (init !== undefined) inits.push(init);
      }
    } as typeof Request;
    try {
      await sent("PUT");
    } finally {
      globalThis.Request = Real;
    }

    expect(inits.filter((i) => i.body instanceof ReadableStream)).toEqual([]);
  });
});
