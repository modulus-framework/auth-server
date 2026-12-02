// FR-ACC-001: the person's own recent sign-ins and refused attempts (GET /account/v1/login-history via the BFF). Read only; no address and no device are shown.
import { parseProblem, type Problem } from "@synvro/shared/problem-details";
import { createTranslator, getCatalog } from "@synvro/shared/i18n";
import { useEffect, useMemo, useState, type ReactNode } from "react";
import { createAccountAuditApi } from "./accountClient.js";
import { messageKeyFor } from "./PasswordScreen.js";
import { redirectToLogin } from "./session.js";

const t = createTranslator(getCatalog("en"));

interface SignIn {
  at: string;
  outcome: "success" | "failure";
  methods: string[];
  failure?: string | null;
}

const when = (value: string): string => new Date(value).toLocaleString("en", { dateStyle: "medium", timeStyle: "short" });

export function LoginHistoryScreen({ getCsrfToken }: { getCsrfToken: () => string | null }): ReactNode {
  const api = useMemo(() => createAccountAuditApi(getCsrfToken), [getCsrfToken]);
  const [items, setItems] = useState<SignIn[] | null>(null);
  const [failure, setFailure] = useState<Problem | null>(null);

  useEffect(() => {
    void (async () => {
      try {
        const { data, error, response } = await api.GET("/account/v1/login-history", {});
        if (response.ok) {
          setItems((data?.items ?? []) as SignIn[]);
          return;
        }
        const problem = parseProblem(error, response.status, response.headers.get("retry-after") ?? undefined);
        if (problem.code === "auth.unauthenticated") redirectToLogin();
        else setFailure(problem);
      } catch {
        setFailure(parseProblem(null));
      }
    })();
  }, [api]);

  return (
    <section aria-labelledby="history-heading">
      <h2 id="history-heading">{t("history.heading")}</h2>
      <p>{t("history.intro")}</p>
      {items === null && failure === null && <p>{t("history.loading")}</p>}
      {items !== null && items.length === 0 && <p>{t("history.empty")}</p>}
      {items !== null && items.length > 0 && (
        <ul>
          {items.map((i, n) => (
            <li key={`${i.at}-${n}`}>
              <strong>{t(i.outcome === "success" ? "history.success" : "history.failure")}</strong> {when(i.at)}
              {i.methods.length > 0 && (
                <p>
                  {t("history.methods")}: {i.methods.join(", ")}
                </p>
              )}
            </li>
          ))}
        </ul>
      )}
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
    </section>
  );
}
