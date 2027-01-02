// FR-ACC-001 / FR-SES-003: the person's own sessions through the account API (GET, DELETE /account/v1/sessions and POST :revoke-all via the BFF).
// The session behind this page is marked and cannot be ended here: signing out does that. Nothing about a device or a place is shown: none is stored yet.
import { parseProblem, type Problem } from "@synvro/shared/problem-details";
import { createTranslator, getCatalog } from "@synvro/shared/i18n";
import { useCallback, useEffect, useMemo, useState, type ReactNode } from "react";
import { createAccountSessionsApi } from "./accountClient.js";
import { messageKeyFor } from "./PasswordScreen.js";
import { redirectToLogin } from "./session.js";

const t = createTranslator(getCatalog("en"));

interface OwnSession {
  id: string;
  createdAt: string;
  lastSeenAt?: string;
  absoluteExpiresAt?: string;
  current?: boolean;
  unusual?: boolean;
}

type Notice = { kind: "ended" } | { kind: "endedOthers" } | { kind: "failed"; problem: Problem } | null;

const when = (value: string | undefined): string => (value === undefined ? "" : new Date(value).toLocaleString("en", { dateStyle: "medium", timeStyle: "short" }));

export function SessionsScreen({ getCsrfToken }: { getCsrfToken: () => string | null }): ReactNode {
  const api = useMemo(() => createAccountSessionsApi(getCsrfToken), [getCsrfToken]);
  const [sessions, setSessions] = useState<OwnSession[] | null>(null);
  const [notice, setNotice] = useState<Notice>(null);
  const [busy, setBusy] = useState(false);

  /** Returns false when the person was sent to sign in again. A failure is shown, never thrown. */
  const handle = useCallback((response: Response, error: unknown): boolean => {
    if (response.ok) return true;
    const problem = parseProblem(error, response.status, response.headers.get("retry-after") ?? undefined);
    if (problem.code === "auth.unauthenticated") {
      redirectToLogin();
      return false;
    }
    setNotice({ kind: "failed", problem });
    return false;
  }, []);

  const load = useCallback(async (): Promise<void> => {
    try {
      const { data, error, response } = await api.GET("/account/v1/sessions", {});
      if (handle(response, error)) setSessions((data?.items ?? []) as OwnSession[]);
    } catch {
      setNotice({ kind: "failed", problem: parseProblem(null) });
    }
  }, [api, handle]);

  useEffect(() => {
    void load();
  }, [load]);

  async function run(action: () => Promise<{ error?: unknown; response: Response }>, done: Notice): Promise<void> {
    setBusy(true);
    setNotice(null);
    try {
      const { error, response } = await action();
      if (handle(response, error)) {
        setNotice(done);
        await load();
      }
    } catch {
      setNotice({ kind: "failed", problem: parseProblem(null) });
    } finally {
      setBusy(false);
    }
  }

  const failure = notice?.kind === "failed" ? notice.problem : null;
  const others = (sessions ?? []).filter((s) => s.current !== true);

  return (
    <section aria-labelledby="sessions-heading">
      <h2 id="sessions-heading">{t("sessions.heading")}</h2>
      <p>{t("sessions.intro")}</p>
      {sessions === null && failure === null && <p>{t("sessions.loading")}</p>}
      {sessions !== null && (
        <ul>
          {sessions.map((s) => (
            <li key={s.id}>
              {s.current === true && <strong>{t("sessions.current")}</strong>}
              {s.unusual === true && <em>{t("sessions.unusual")}</em>}
              <p>
                {t("sessions.signedInAt")}: {when(s.createdAt)}
              </p>
              <p>
                {t("sessions.lastSeen")}: {when(s.lastSeenAt)}
              </p>
              <p>
                {t("sessions.endsAtLatest")}: {when(s.absoluteExpiresAt)}
              </p>
              {s.current !== true && (
                <button type="button" disabled={busy} onClick={() => void run(() => api.DELETE("/account/v1/sessions/{sessionId}", { params: { path: { sessionId: s.id } } }), { kind: "ended" })}>
                  {t("sessions.end")}
                </button>
              )}
            </li>
          ))}
        </ul>
      )}
      {others.length > 0 && (
        <button type="button" disabled={busy} onClick={() => void run(() => api.POST("/account/v1/sessions:revoke-all", {}), { kind: "endedOthers" })}>
          {t("sessions.endOthers")}
        </button>
      )}
      <div aria-live="polite">
        {notice?.kind === "ended" && <p role="status">{t("sessions.ended")}</p>}
        {notice?.kind === "endedOthers" && <p role="status">{t("sessions.endedOthers")}</p>}
        {failure !== null && (
          <div role="alert">
            <p>{t(messageKeyFor(failure))}</p>
            {failure.correlationId !== undefined && (
              <p>
                {t("common.error.correlationId")}: <code>{failure.correlationId}</code>
              </p>
            )}
          </div>
        )}
      </div>
    </section>
  );
}
