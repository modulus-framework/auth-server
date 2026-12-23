// FR-ACC-001 / FR-FED-004: the person's accounts at external identity providers (GET, DELETE /account/v1/linked-accounts via the BFF). The server refuses to remove
// the only way to sign in; adding one happens at sign-in, never from here.
import { createFederationClient, type LinkedAccount } from "@synvro/shared/api";
import { parseProblem, type Problem } from "@synvro/shared/problem-details";
import { createTranslator, getCatalog } from "@synvro/shared/i18n";
import { useCallback, useEffect, useMemo, useState, type ReactNode } from "react";
import { rewriteToBff } from "./accountClient.js";
import { messageKeyFor } from "./PasswordScreen.js";
import { redirectToLogin } from "./session.js";

const t = createTranslator(getCatalog("en"));

type Notice = { kind: "removed" } | { kind: "failed"; problem: Problem } | null;

export function LinkedAccountsScreen({ getCsrfToken }: { getCsrfToken: () => string | null }): ReactNode {
  const api = useMemo(
    () => createFederationClient({ getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff(globalThis.fetch.bind(globalThis)) }),
    [getCsrfToken],
  );
  const [links, setLinks] = useState<LinkedAccount[] | null>(null);
  const [notice, setNotice] = useState<Notice>(null);
  const [busy, setBusy] = useState(false);

  /** Returns false when the request failed. A failure is shown, never thrown. */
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
      const { data, error, response } = await api.GET("/account/v1/linked-accounts", {});
      if (handle(response, error)) setLinks(data?.items ?? []);
    } catch {
      setNotice({ kind: "failed", problem: parseProblem(null) });
    }
  }, [api, handle]);

  useEffect(() => {
    void load();
  }, [load]);

  async function remove(linkId: string): Promise<void> {
    setBusy(true);
    setNotice(null);
    try {
      const { error, response } = await api.DELETE("/account/v1/linked-accounts/{linkId}", { params: { path: { linkId } } });
      if (handle(response, error)) {
        setNotice({ kind: "removed" });
        await load();
      }
    } catch {
      setNotice({ kind: "failed", problem: parseProblem(null) });
    } finally {
      setBusy(false);
    }
  }

  const failure = notice?.kind === "failed" ? notice.problem : null;

  return (
    <section aria-labelledby="linked-heading">
      <h2 id="linked-heading">{t("linked.heading")}</h2>
      <p>{t("linked.intro")}</p>
      {links === null && failure === null && <p>{t("linked.loading")}</p>}
      {links !== null && links.length === 0 && <p>{t("linked.none")}</p>}
      {links !== null && links.length > 0 && (
        <ul>
          {links.map((link) => (
            <li key={link.id}>
              <strong>{link.displayName ?? link.alias}</strong>
              <p>
                {t("linked.since")}: {new Date(link.linkedAt).toLocaleDateString("en", { dateStyle: "medium" })}
              </p>
              <button type="button" disabled={busy} aria-label={`${t("linked.remove")}: ${link.displayName ?? link.alias}`} onClick={() => void remove(link.id)}>
                {t("linked.remove")}
              </button>
            </li>
          ))}
        </ul>
      )}
      <div aria-live="polite">
        {notice?.kind === "removed" && <p role="status">{t("linked.removed")}</p>}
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
