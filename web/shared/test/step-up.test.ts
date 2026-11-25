// Tests for the step-up and CSRF retry flows (FR-CON-005; web/README.md "Errors").
// Tag: FR=FR-CON-005
import { describe, expect, it, vi } from "vitest";
import { problemFromResponse } from "../src/problem-details/index.js";
import { retryOnceOnCsrfInvalid, runWithStepUp } from "../src/step-up/index.js";

function problem(status: number, code: string, extra: Record<string, unknown> = {}): Response {
  return new Response(JSON.stringify({ status, code, ...extra }), {
    status,
    headers: { "content-type": "application/problem+json" },
  });
}

describe("runWithStepUp [FR=FR-CON-005]", () => {
  it("returns the result directly when the first attempt succeeds", async () => {
    const op = vi.fn(async () => ({ ok: true as const, value: 42 }));
    const reauth = vi.fn(async () => undefined);
    const result = await runWithStepUp(op, reauth);
    expect(result).toEqual({ ok: true, value: 42 });
    expect(reauth).not.toHaveBeenCalled();
    expect(op).toHaveBeenCalledTimes(1);
  });

  it("re-authenticates and retries once on auth.step_up_required", async () => {
    const op = vi
      .fn()
      .mockResolvedValueOnce({ ok: false as const, response: problem(403, "auth.step_up_required") })
      .mockResolvedValueOnce({ ok: true as const, value: "done" });
    const reauth = vi.fn(async () => undefined);
    const result = await runWithStepUp(op, reauth);
    expect(result).toEqual({ ok: true, value: "done" });
    expect(reauth).toHaveBeenCalledTimes(1);
    expect(op).toHaveBeenCalledTimes(2);
  });

  it("does not retry more than once (second step_up surfaces)", async () => {
    const op = vi.fn(async () => ({ ok: false as const, response: problem(403, "auth.step_up_required") }));
    const reauth = vi.fn(async () => undefined);
    const result = await runWithStepUp(op, reauth);
    expect(result.ok).toBe(false);
    if (!result.ok) {
      const p = await problemFromResponse(result.response);
      expect(p.code).toBe("auth.step_up_required");
    }
    expect(op).toHaveBeenCalledTimes(2);
  });

  it("does not re-authenticate for other failures", async () => {
    const op = vi.fn(async () => ({ ok: false as const, response: problem(403, "authz.denied") }));
    const reauth = vi.fn(async () => undefined);
    const result = await runWithStepUp(op, reauth);
    expect(result.ok).toBe(false);
    expect(reauth).not.toHaveBeenCalled();
  });
});

describe("retryOnceOnCsrfInvalid [FR=FR-CON-005]", () => {
  it("refreshes the session and retries once on csrf.invalid", async () => {
    const op = vi
      .fn()
      .mockResolvedValueOnce({ ok: false as const, response: problem(403, "csrf.invalid") })
      .mockResolvedValueOnce({ ok: true as const, value: "done" });
    const refresh = vi.fn(async () => undefined);
    const result = await retryOnceOnCsrfInvalid(op, refresh);
    expect(result).toEqual({ ok: true, value: "done" });
    expect(refresh).toHaveBeenCalledTimes(1);
    expect(op).toHaveBeenCalledTimes(2);
  });

  it("does not refresh for other problems", async () => {
    const op = vi.fn(async () => ({ ok: false as const, response: problem(422, "validation.failed") }));
    const refresh = vi.fn(async () => undefined);
    const result = await retryOnceOnCsrfInvalid(op, refresh);
    expect(result.ok).toBe(false);
    expect(refresh).not.toHaveBeenCalled();
    expect(op).toHaveBeenCalledTimes(1);
  });
});
