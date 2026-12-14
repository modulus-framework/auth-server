// FR-ACC-001 / FR-USR-009 (AS-USR-47 to AS-USR-49): the person asks for their account to be deleted after 14 days, sees the date, and can cancel until then.
// The password and code live in component state only and are cleared once the request is answered.
import { parseProblem, type Problem } from "@synvro/shared/problem-details";
import { createTranslator, getCatalog } from "@synvro/shared/i18n";
import { useCallback, useEffect, useMemo, useState, type FormEvent, type ReactNode } from "react";
import { createAccountApi } from "./accountClient.js";
import { messageKeyFor } from "./PasswordScreen.js";
import { redirectToLogin } from "./session.js";

const t = createTranslator(getCatalog("en"));

type Pending = { scheduledFor: string };

export function DeletionScreen({ getCsrfToken }: { getCsrfToken: () => string | null }): ReactNode {
  const api = useMemo(() => createAccountApi(getCsrfToken), [getCsrfToken]);
  // undefined while it is being read; null when nothing is pending.
  const [pending, setPending] = useState<Pending | null | undefined>(undefined);
  const [password, setPassword] = useState("");
  const [code, setCode] = useState("");
  const [confirmed, setConfirmed] = useState(false);
  const [busy, setBusy] = useState(false);
  const [missing, setMissing] = useState(false);
  const [failure, setFailure] = useState<Problem | null>(null);

  const fail = useCallback((problem: Problem) => {
    if (problem.code === "auth.unauthenticated") {
      redirectToLogin();
      return;
    }
    setFailure(problem);
  }, []);

  useEffect(() => {
    let current = true;
    void (async () => {
      try {
        const { data, error, response } = await api.GET("/account/v1/deletion-request");
        if (!current) return;
        if (response.ok && data !== undefined) setPending(data);
        else if (response.status === 404) setPending(null);
        else fail(parseProblem(error, response.status));
      } catch {
        if (current) fail(parseProblem(null));
      }
    })();
    return () => {
      current = false;
    };
  }, [api, fail]);

  async function request(event: FormEvent): Promise<void> {
    event.preventDefault();
    setFailure(null);
    if (password === "" || !confirmed) {
      setMissing(true);
      return;
    }
    setMissing(false);
    setBusy(true);
    try {
      const { data, error, response } = await api.POST("/account/v1/deletion-request", {
        body: { confirm: true, currentPassword: password, code: code.trim() === "" ? null : code.trim() },
      });
      if (response.ok && data !== undefined) {
        setPassword("");
        setCode("");
        setConfirmed(false);
        setPending(data);
      } else {
        fail(parseProblem(error, response.status, response.headers.get("retry-after") ?? undefined));
      }
    } catch {
      fail(parseProblem(null));
    } finally {
      setBusy(false);
    }
  }

  async function cancel(): Promise<void> {
    setFailure(null);
    setBusy(true);
    try {
      const { error, response } = await api.DELETE("/account/v1/deletion-request");
      if (response.ok) setPending(null);
      else fail(parseProblem(error, response.status));
    } catch {
      fail(parseProblem(null));
    } finally {
      setBusy(false);
    }
  }

  return (
    <section aria-labelledby="deletion-heading">
      <h2 id="deletion-heading">{t("deletion.heading")}</h2>
      {pending === undefined && failure === null && <p aria-busy="true">{t("account.loading")}</p>}
      {pending !== undefined && pending !== null && (
        <>
          <p role="status">{t("deletion.pending").replace("{date}", new Date(pending.scheduledFor).toLocaleString("en"))}</p>
          <button type="button" onClick={() => void cancel()} disabled={busy}>
            {t("deletion.cancel")}
          </button>
        </>
      )}
      {pending === null && (
        <>
          <p>{t("deletion.intro")}</p>
          <form onSubmit={(e) => void request(e)} noValidate>
            <label>
              {t("password.current")}
              <input type="password" name="current" autoComplete="current-password" value={password} onChange={(e) => setPassword(e.target.value)} disabled={busy} />
            </label>
            <label>
              {t("deletion.code")}
              <input type="text" name="code" autoComplete="one-time-code" value={code} onChange={(e) => setCode(e.target.value)} disabled={busy} />
            </label>
            <label>
              <input type="checkbox" name="confirm" checked={confirmed} onChange={(e) => setConfirmed(e.target.checked)} disabled={busy} />
              {t("deletion.confirm")}
            </label>
            <button type="submit" disabled={busy}>
              {t("deletion.submit")}
            </button>
          </form>
        </>
      )}
      <div aria-live="polite">
        {missing && <p role="alert">{t("deletion.required")}</p>}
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
