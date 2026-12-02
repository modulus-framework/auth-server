// FR-ACC-001: the person's own profile through the account API (GET, PATCH /account/v1/profile via the BFF).
// Name, language and time zone can be edited; the username and the email address are shown only.
import { parseProblem, type Problem } from "@synvro/shared/problem-details";
import { createTranslator, getCatalog } from "@synvro/shared/i18n";
import { useCallback, useEffect, useMemo, useState, type FormEvent, type ReactNode } from "react";
import { createAccountApi } from "./accountClient.js";
import { messageKeyFor } from "./PasswordScreen.js";
import { redirectToLogin } from "./session.js";

const t = createTranslator(getCatalog("en"));

interface Profile {
  username: string;
  displayName?: string | null;
  locale?: string | null;
  timezone?: string | null;
  email?: string | null;
  emailVerified: boolean;
}

export function ProfileScreen({ getCsrfToken }: { getCsrfToken: () => string | null }): ReactNode {
  const api = useMemo(() => createAccountApi(getCsrfToken), [getCsrfToken]);
  const [profile, setProfile] = useState<Profile | null>(null);
  const [displayName, setDisplayName] = useState("");
  const [locale, setLocale] = useState("");
  const [timezone, setTimezone] = useState("");
  const [failure, setFailure] = useState<Problem | null>(null);
  const [saved, setSaved] = useState(false);
  const [busy, setBusy] = useState(false);

  const show = useCallback((p: Profile): void => {
    setProfile(p);
    setDisplayName(p.displayName ?? "");
    setLocale(p.locale ?? "");
    setTimezone(p.timezone ?? "");
  }, []);

  const handle = useCallback((response: Response, error: unknown): boolean => {
    if (response.ok) return true;
    const problem = parseProblem(error, response.status, response.headers.get("retry-after") ?? undefined);
    if (problem.code === "auth.unauthenticated") {
      redirectToLogin();
    } else {
      setFailure(problem);
    }
    return false;
  }, []);

  useEffect(() => {
    void (async () => {
      try {
        const { data, error, response } = await api.GET("/account/v1/profile", {});
        if (handle(response, error)) show(data as Profile);
      } catch {
        setFailure(parseProblem(null));
      }
    })();
  }, [api, handle, show]);

  async function submit(event: FormEvent): Promise<void> {
    event.preventDefault();
    setBusy(true);
    setFailure(null);
    setSaved(false);
    try {
      const { data, error, response } = await api.PATCH("/account/v1/profile", { body: { displayName, locale, timezone } });
      if (handle(response, error)) {
        show(data as Profile);
        setSaved(true);
      }
    } catch {
      setFailure(parseProblem(null));
    } finally {
      setBusy(false);
    }
  }

  return (
    <section aria-labelledby="profile-heading">
      <h2 id="profile-heading">{t("profile.heading")}</h2>
      <p>{t("profile.intro")}</p>
      {profile === null && failure === null && <p>{t("profile.loading")}</p>}
      {profile !== null && (
        <>
          <dl>
            <dt>{t("profile.username")}</dt>
            <dd>{profile.username}</dd>
            {profile.email !== null && profile.email !== undefined && (
              <>
                <dt>{t("profile.email")}</dt>
                <dd>
                  {profile.email}
                  {!profile.emailVerified && ` (${t("profile.emailUnverified")})`}
                </dd>
              </>
            )}
          </dl>
          <form onSubmit={(e) => void submit(e)}>
            <label>
              {t("profile.displayName")}
              <input value={displayName} onChange={(e) => setDisplayName(e.target.value)} maxLength={200} autoComplete="name" />
            </label>
            <label>
              {t("profile.locale")}
              <input value={locale} onChange={(e) => setLocale(e.target.value)} maxLength={200} />
            </label>
            <label>
              {t("profile.timezone")}
              <input value={timezone} onChange={(e) => setTimezone(e.target.value)} maxLength={200} />
            </label>
            <button type="submit" disabled={busy}>
              {t("profile.save")}
            </button>
          </form>
        </>
      )}
      <div aria-live="polite">
        {saved && <p role="status">{t("profile.saved")}</p>}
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
