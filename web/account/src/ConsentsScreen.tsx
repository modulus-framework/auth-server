// FR-ACC-001 / FR-CNS-003: the person's own consents through the account API (GET /account/v1/consents, DELETE /account/v1/consents/{applicationId} via the BFF).
// Taking a consent back also ends the application's tokens for the person; the list is read again afterwards.
import { parseProblem, type Problem } from "@synvro/shared/problem-details";
import { createTranslator, getCatalog } from "@synvro/shared/i18n";
import { useCallback, useEffect, useMemo, useState, type ReactNode } from "react";
import { createAccountConsentApi } from "./accountClient.js";
import { messageKeyFor } from "./PasswordScreen.js";
import { redirectToLogin } from "./session.js";

const t = createTranslator(getCatalog("en"));

interface Consent {
  id: string;
  applicationId: string;
  applicationName: string;
  grantedScopes: string[];
  grantedAt: string;
  expiresAt?: string | null;
}

const when = (value: string): string => new Date(value).toLocaleString("en", { dateStyle: "medium", timeStyle: "short" });

export function ConsentsScreen({ getCsrfToken }: { getCsrfToken: () => string | null }): ReactNode {
  const api = useMemo(() => createAccountConsentApi(getCsrfToken), [getCsrfToken]);
  const [items, setItems] = useState<Consent[] | null>(null);
  const [failure, setFailure] = useState<Problem | null>(null);
  const [revoked, setRevoked] = useState(false);
  const [busy, setBusy] = useState(false);

  const handle = useCallback((response: Response, error: unknown): boolean => {
    if (response.ok) return true;
    const problem = parseProblem(error, response.status, response.headers.get("retry-after") ?? undefined);
    if (problem.code === "auth.unauthenticated") redirectToLogin();
    else setFailure(problem);
    return false;
  }, []);

  const load = useCallback(async (): Promise<void> => {
    try {
      const { data, error, response } = await api.GET("/account/v1/consents", {});
      if (handle(response, error)) setItems((data?.items ?? []) as Consent[]);
    } catch {
      setFailure(parseProblem(null));
    }
  }, [api, handle]);

  useEffect(() => {
    void load();
  }, [load]);

  async function revoke(applicationId: string): Promise<void> {
    setBusy(true);
    setFailure(null);
    setRevoked(false);
    try {
      const { error, response } = await api.DELETE("/account/v1/consents/{appId}", { params: { path: { appId: applicationId } } });
      if (handle(response, error)) {
        setRevoked(true);
        await load();
      }
    } catch {
      setFailure(parseProblem(null));
    } finally {
      setBusy(false);
    }
  }

  return (
    <section aria-labelledby="consents-heading">
      <h2 id="consents-heading">{t("consents.heading")}</h2>
      <p>{t("consents.intro")}</p>
      {items === null && failure === null && <p>{t("consents.loading")}</p>}
      {items !== null && items.length === 0 && <p>{t("consents.empty")}</p>}
      {items !== null && items.length > 0 && (
        <ul>
          {items.map((c) => (
            <li key={c.id}>
              <strong>{c.applicationName}</strong>
              <p>
                {t("consents.scopes")}: {c.grantedScopes.join(", ")}
              </p>
              <p>
                {t("consents.since")}: {when(c.grantedAt)}
              </p>
              {c.expiresAt !== null && c.expiresAt !== undefined && (
                <p>
                  {t("consents.expires")}: {when(c.expiresAt)}
                </p>
              )}
              <button type="button" disabled={busy} onClick={() => void revoke(c.applicationId)}>
                {t("consents.revoke")}
              </button>
            </li>
          ))}
        </ul>
      )}
      <div aria-live="polite">
        {revoked && <p role="status">{t("consents.revoked")}</p>}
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
