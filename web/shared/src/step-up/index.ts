// Step-up (re-authentication) and CSRF retry flows shared by both SPAs.
// `auth.step_up_required` (403, x-step-up max_age_seconds): run re-authentication
// via the BFF, then retry the operation once. `csrf.invalid` (403): refetch
// GET /bff/user for a fresh token (it changes at login and on privilege changes),
// then retry once. See web/README.md "Errors" and security-baseline.md.
import { parseProblem } from "../problem-details/index.js";

export type OperationResult<T> =
  | { ok: true; value: T }
  | { ok: false; response: Response; /** Parsed problem body, when the caller already consumed the response. */ error?: unknown };

/** Re-authenticate through the BFF; resolves when the user returns. */
export type Reauthenticate = () => Promise<void>;

/** Refresh the BFF session (GET /bff/user) to pick up a new CSRF token. */
export type SessionRefresh = () => Promise<void>;

async function isStepUpRequired(result: OperationResult<unknown>): Promise<boolean> {
  return (await problemOf(result)).code === "auth.step_up_required";
}

async function isCsrfInvalid(result: OperationResult<unknown>): Promise<boolean> {
  return (await problemOf(result)).code === "csrf.invalid";
}

/** Prefer the parsed error the caller carried; fall back to cloning the response. */
async function problemOf(result: OperationResult<unknown>): Promise<ReturnType<typeof parseProblem>> {
  if (result.ok) {
    return parseProblem(null);
  }
  if (result.error !== undefined) {
    return parseProblem(result.error, result.response.status);
  }
  let body: unknown = null;
  try {
    body = await result.response.clone().json();
  } catch {
    body = null;
  }
  return parseProblem(body, result.response.status);
}

/**
 * Run a state-changing operation; on `auth.step_up_required` re-authenticate and
 * retry exactly once. Other failures surface unchanged.
 */
export async function runWithStepUp<T>(op: () => Promise<OperationResult<T>>, reauthenticate: Reauthenticate): Promise<OperationResult<T>> {
  const first = await op();
  if (first.ok) return first;
  if (!(await isStepUpRequired(first))) return first;
  await reauthenticate();
  return op();
}

/**
 * Run a state-changing operation; on `csrf.invalid` refresh the session (new CSRF
 * token) and retry exactly once. Other failures surface unchanged.
 */
export async function retryOnceOnCsrfInvalid<T>(op: () => Promise<OperationResult<T>>, refresh: SessionRefresh): Promise<OperationResult<T>> {
  const first = await op();
  if (first.ok) return first;
  if (!(await isCsrfInvalid(first))) return first;
  await refresh();
  return op();
}
