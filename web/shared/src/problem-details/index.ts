// RFC 9457 problem details handling for the Synvro SPAs.
// Every admin/account API failure is application/problem+json with `code`, `traceId`,
// `correlationId` and, for validation, `errors[{field, code, message}]`.
// See web/README.md ("Errors") and docs/architecture/api/openapi-common.yaml.

export const KnownErrorCode = {
  Unknown: "unknown",
  Unauthenticated: "auth.unauthenticated",
  StepUpRequired: "auth.step_up_required",
  Denied: "authz.denied",
  CsrfInvalid: "csrf.invalid",
  ConcurrencyStale: "concurrency.stale",
  RateLimitExceeded: "rate_limit.exceeded",
  ValidationFailed: "validation.failed",
  PlatformMaintenance: "platform.maintenance",
  ServiceUnavailable: "service.unavailable",
} as const;
export type KnownErrorCode = (typeof KnownErrorCode)[keyof typeof KnownErrorCode];

export interface ProblemError {
  field: string;
  code: string;
  message: string;
}

export interface Problem {
  /** Normalised, known error code — always one of KnownErrorCode. */
  code: KnownErrorCode;
  /** The raw `code` from the server, when it was not recognised. */
  originalCode?: string;
  title: string;
  status: number;
  traceId?: string;
  correlationId?: string;
  errors: ProblemError[];
  /** Seconds from the Retry-After header (rate_limit.exceeded). */
  retryAfterSeconds?: number;
}

/** Statuses whose meaning is unambiguous even when the body is malformed. */
const STATUS_FALLBACK: Partial<Record<number, KnownErrorCode>> = {
  401: KnownErrorCode.Unauthenticated,
  412: KnownErrorCode.ConcurrencyStale,
  429: KnownErrorCode.RateLimitExceeded,
  503: KnownErrorCode.ServiceUnavailable,
};

const CODES = new Set<string>(Object.values(KnownErrorCode));

/** Normalise a parsed problem+json body (or garbage) into a typed Problem. */
export function parseProblem(body: unknown, status = 0, retryAfter?: string): Problem {
  const raw = (typeof body === "object" && body !== null ? body : {}) as Record<string, unknown>;

  const rawCode = typeof raw.code === "string" ? raw.code : undefined;
  const rawStatus = typeof raw.status === "number" ? raw.status : status;
  let code: KnownErrorCode;
  let originalCode: string | undefined;
  if (rawCode !== undefined && CODES.has(rawCode)) {
    code = rawCode as KnownErrorCode;
  } else {
    code = STATUS_FALLBACK[rawStatus] ?? KnownErrorCode.Unknown;
    originalCode = rawCode;
  }

  const errors = Array.isArray(raw.errors)
    ? raw.errors
        .filter((e): e is Record<string, unknown> => typeof e === "object" && e !== null)
        .map((e) => ({
          field: typeof e.field === "string" ? e.field : "",
          code: typeof e.code === "string" ? e.code : "",
          message: typeof e.message === "string" ? e.message : "",
        }))
    : [];

  const retryAfterSeconds =
    retryAfter !== undefined && Number.isFinite(Number(retryAfter)) ? Number(retryAfter) : undefined;

  return {
    code,
    ...(originalCode !== undefined ? { originalCode } : {}),
    title: typeof raw.title === "string" ? raw.title : code,
    status: rawStatus,
    ...(typeof raw.traceId === "string" ? { traceId: raw.traceId } : {}),
    ...(typeof raw.correlationId === "string" ? { correlationId: raw.correlationId } : {}),
    errors,
    ...(retryAfterSeconds !== undefined ? { retryAfterSeconds } : {}),
  };
}

/** Read a Response as a Problem, tolerating HTML error pages and empty bodies. */
export async function problemFromResponse(res: Response): Promise<Problem> {
  let body: unknown = null;
  const contentType = res.headers.get("content-type") ?? "";
  if (contentType.includes("json")) {
    try {
      body = await res.json();
    } catch {
      body = null;
    }
  }
  return parseProblem(body, res.status, res.headers.get("retry-after") ?? undefined);
}
