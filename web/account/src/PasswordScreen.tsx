// FR-ACC-001 / FR-USR-003 (AS-USR-46): change the password through the account API (POST /account/v1/password:change via the BFF).
// Nothing here is stored: the three fields live in component state only and are cleared when the change is saved.
import { parseProblem, type Problem } from "@synvro/shared/problem-details";
import { createTranslator, getCatalog } from "@synvro/shared/i18n";
import { useMemo, useState, type FormEvent, type ReactNode } from "react";
import { createAccountApi } from "./accountClient.js";
import { redirectToLogin } from "./session.js";

const t = createTranslator(getCatalog("en"));

type State = { status: "idle" } | { status: "saving" } | { status: "done" } | { status: "invalid"; messageKey: string } | { status: "failed"; problem: Problem };

/** The message for a failure: a code with its own text, else the known code's, else the generic one. */
export function messageKeyFor(problem: Problem): string {
  const own = problem.originalCode !== undefined ? `error.${problem.originalCode}` : undefined;
  return own !== undefined && t(own) !== own ? own : `error.${problem.code}`;
}

export function PasswordScreen({ getCsrfToken }: { getCsrfToken: () => string | null }): ReactNode {
  const api = useMemo(() => createAccountApi(getCsrfToken), [getCsrfToken]);
  const [current, setCurrent] = useState("");
  const [next, setNext] = useState("");
  const [again, setAgain] = useState("");
  const [state, setState] = useState<State>({ status: "idle" });

  async function submit(event: FormEvent): Promise<void> {
    event.preventDefault();
    if (current === "" || next === "" || again === "") {
      setState({ status: "invalid", messageKey: "password.required" });
      return;
    }
    if (next !== again) {
      setState({ status: "invalid", messageKey: "password.mismatch" });
      return;
    }
    setState({ status: "saving" });
    try {
      const { error, response } = await api.POST("/account/v1/password:change", { body: { currentPassword: current, newPassword: next } });
      if (response.ok) {
        setCurrent("");
        setNext("");
        setAgain("");
        setState({ status: "done" });
        return;
      }
      const problem = parseProblem(error, response.status, response.headers.get("retry-after") ?? undefined);
      if (problem.code === "auth.unauthenticated") {
        redirectToLogin();
        return;
      }
      setState({ status: "failed", problem });
    } catch {
      setState({ status: "failed", problem: parseProblem(null) });
    }
  }

  const busy = state.status === "saving";
  const failure = state.status === "failed" ? state.problem : null;
  const needsSecondStep = failure?.originalCode === "account.second_step_required";

  return (
    <section aria-labelledby="password-heading">
      <h2 id="password-heading">{t("password.heading")}</h2>
      <p>{t("password.intro")}</p>
      <form onSubmit={(e) => void submit(e)} noValidate>
        <label>
          {t("password.current")}
          <input type="password" name="current" autoComplete="current-password" value={current} onChange={(e) => setCurrent(e.target.value)} disabled={busy} />
        </label>
        <label>
          {t("password.new")}
          <input type="password" name="new" autoComplete="new-password" value={next} onChange={(e) => setNext(e.target.value)} disabled={busy} />
        </label>
        <label>
          {t("password.confirm")}
          <input type="password" name="again" autoComplete="new-password" value={again} onChange={(e) => setAgain(e.target.value)} disabled={busy} />
        </label>
        <button type="submit" disabled={busy}>
          {busy ? t("password.saving") : t("password.submit")}
        </button>
      </form>
      <div aria-live="polite">
        {state.status === "done" && <p role="status">{t("password.done")}</p>}
        {state.status === "invalid" && <p role="alert">{t(state.messageKey)}</p>}
        {failure !== null && (
          <div role="alert">
            <p>{t(messageKeyFor(failure))}</p>
            {failure.retryAfterSeconds !== undefined && <p>{failure.retryAfterSeconds} s</p>}
            {needsSecondStep && (
              <button type="button" onClick={() => redirectToLogin(true)}>
                {t("password.reauthenticate")}
              </button>
            )}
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
