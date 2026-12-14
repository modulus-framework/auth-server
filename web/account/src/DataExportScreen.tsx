// FR-ACC-001 / FR-USR-009 (AS-USR-51): the person asks for a copy of their data and downloads it. The file is built by the server when the link is followed; nothing is kept here.
import { parseProblem, type Problem } from "@synvro/shared/problem-details";
import { createTranslator, getCatalog } from "@synvro/shared/i18n";
import { useMemo, useState, type ReactNode } from "react";
import { createAccountApi } from "./accountClient.js";
import { messageKeyFor } from "./PasswordScreen.js";
import { redirectToLogin } from "./session.js";

const t = createTranslator(getCatalog("en"));

export function DataExportScreen({ getCsrfToken }: { getCsrfToken: () => string | null }): ReactNode {
  const api = useMemo(() => createAccountApi(getCsrfToken), [getCsrfToken]);
  const [job, setJob] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<Problem | null>(null);

  async function prepare(): Promise<void> {
    setBusy(true);
    setFailure(null);
    setJob(null);
    try {
      const { data, error, response } = await api.GET("/account/v1/data-export");
      if (response.ok && data?.jobId !== undefined) {
        setJob(data.jobId);
      } else {
        const problem = parseProblem(error, response.status, response.headers.get("retry-after") ?? undefined);
        if (problem.code === "auth.unauthenticated") redirectToLogin();
        else setFailure(problem);
      }
    } catch {
      setFailure(parseProblem(null));
    } finally {
      setBusy(false);
    }
  }

  return (
    <section aria-labelledby="export-heading">
      <h2 id="export-heading">{t("export.heading")}</h2>
      <p>{t("export.intro")}</p>
      <button type="button" onClick={() => void prepare()} disabled={busy}>
        {t("export.prepare")}
      </button>
      <div aria-live="polite">
        {job !== null && (
          <p>
            <a href={`/account/bff/api/data-export/${encodeURIComponent(job)}`} download="my-data.json">
              {t("export.download")}
            </a>
          </p>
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
      </div>
    </section>
  );
}
