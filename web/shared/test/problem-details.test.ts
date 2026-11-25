// Tests for problem-details handling (FR-CON-005, FR-ACC-005; see web/README.md "Errors").
// Tag: FR=FR-CON-005
import { describe, expect, it } from "vitest";
import {
  KnownErrorCode,
  parseProblem,
  problemFromResponse,
  type Problem,
} from "../src/problem-details/index.js";

function jsonProblem(body: unknown, init?: ResponseInit): Response {
  return new Response(JSON.stringify(body), {
    headers: { "content-type": "application/problem+json" },
    ...init,
  });
}

describe("parseProblem [FR=FR-CON-005]", () => {
  it("maps a full problem+json body to a typed Problem", () => {
    const p = parseProblem({
      type: "https://docs.synvro.dev/errors/validation.failed",
      title: "Validation failed",
      status: 422,
      code: "validation.failed",
      traceId: "t-1",
      correlationId: "c-1",
      errors: [{ field: "displayName", code: "required", message: "Display name is required." }],
    });
    expect(p.code).toBe("validation.failed");
    expect(p.status).toBe(422);
    expect(p.correlationId).toBe("c-1");
    expect(p.errors).toHaveLength(1);
  });

  it("falls back to an unknown code for unrecognised codes", () => {
    const p = parseProblem({ status: 500, code: "db.exploded", title: "Boom" });
    expect(p.code).toBe(KnownErrorCode.Unknown);
    expect(p.originalCode).toBe("db.exploded");
  });

  it("survives a non-problem body (HTML error page, empty body)", () => {
    const p = parseProblem(null);
    expect(p.code).toBe(KnownErrorCode.Unknown);
    expect(p.status).toBe(0);
  });
});

describe("problemFromResponse [FR=FR-CON-005]", () => {
  const cases: Array<{ code: KnownErrorCode; status: number }> = [
    { code: KnownErrorCode.Unauthenticated, status: 401 },
    { code: KnownErrorCode.StepUpRequired, status: 403 },
    { code: KnownErrorCode.Denied, status: 403 },
    { code: KnownErrorCode.CsrfInvalid, status: 403 },
    { code: KnownErrorCode.ConcurrencyStale, status: 412 },
    { code: KnownErrorCode.RateLimitExceeded, status: 429 },
    { code: KnownErrorCode.ValidationFailed, status: 422 },
    { code: KnownErrorCode.PlatformMaintenance, status: 503 },
    { code: KnownErrorCode.ServiceUnavailable, status: 503 },
  ];
  for (const { code, status } of cases) {
    it(`recognises ${code} (${status})`, async () => {
      const res = jsonProblem({ status, code, title: code });
      const p = await problemFromResponse(res);
      expect(p.code).toBe(code);
    });
  }

  it("captures Retry-After for rate_limit.exceeded", async () => {
    const res = jsonProblem({ status: 429, code: "rate_limit.exceeded" }, {
      headers: { "content-type": "application/problem+json", "retry-after": "12" },
    });
    const p = await problemFromResponse(res);
    expect(p.retryAfterSeconds).toBe(12);
  });

  it("maps a 401 with an unexpected shape to unauthenticated (status wins for 401/412)", async () => {
    const res = jsonProblem({ status: 401 });
    const p = await problemFromResponse(res);
    expect(p.code).toBe(KnownErrorCode.Unauthenticated);
  });
});

describe("type shape", () => {
  it("Problem exposes fields the error boundary renders", () => {
    const p: Problem = parseProblem({ status: 400, code: "validation.failed", correlationId: "c" });
    expect(typeof p.correlationId).toBe("string");
    expect(Array.isArray(p.errors)).toBe(true);
  });
});
