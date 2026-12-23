// FR-ACC-001 shell: the session from /account/bff/user, section navigation. Only the password section has an API so far;
// the others say they are not available yet and are added with their APIs (spec 018 proposal, section 2).
import { createTranslator, getCatalog } from "@synvro/shared/i18n";
import { useEffect, useState, type ReactNode } from "react";
import { ErrorBoundary } from "./ErrorBoundary.js";
import { ConsentsScreen } from "./ConsentsScreen.js";
import { DataExportScreen } from "./DataExportScreen.js";
import { DeletionScreen } from "./DeletionScreen.js";
import { LoginHistoryScreen } from "./LoginHistoryScreen.js";
import { MfaScreen } from "./MfaScreen.js";
import { ProfileScreen } from "./ProfileScreen.js";
import { LinkedAccountsScreen } from "./LinkedAccountsScreen.js";
import { SessionsScreen } from "./SessionsScreen.js";
import { PasswordScreen } from "./PasswordScreen.js";
import { accountSections } from "./sections.js";
import { redirectToLogin, useSession } from "./session.js";

const t = createTranslator(getCatalog("en"));

function currentSectionId(): string {
  const hash = window.location.hash.replace(/^#/, "");
  return accountSections.some((s) => s.id === hash) ? hash : "profile";
}

export function App(): ReactNode {
  const session = useSession();
  const [active, setActive] = useState(currentSectionId);

  useEffect(() => {
    if (session.status === "unauthenticated") {
      redirectToLogin();
    }
  }, [session.status]);

  useEffect(() => {
    const onHash = (): void => setActive(currentSectionId());
    window.addEventListener("hashchange", onHash);
    return () => window.removeEventListener("hashchange", onHash);
  }, []);

  if (session.status === "loading") {
    return <p aria-busy="true">{t("account.loading")}</p>;
  }
  if (session.status === "unauthenticated") {
    return <p>{t("account.redirecting")}</p>;
  }
  if (session.status === "error") {
    const p = session.problem!;
    return (
      <div role="alert">
        <p>{p.title}</p>
        {p.correlationId !== undefined && (
          <p>
            {t("common.error.correlationId")}: <code>{p.correlationId}</code>
          </p>
        )}
      </div>
    );
  }

  const user = session.user!;
  return (
    <ErrorBoundary>
      <a href="#main" className="skip-link">
        {t("account.skipToContent")}
      </a>
      <header>
        <h1>{t("account.title")}</h1>
        <p>{t("account.signedInAs").replace("{name}", user.displayName)}</p>
        <a href="/account/bff/logout">{t("account.signOut")}</a>
      </header>
      <nav aria-label={t("account.nav")}>
        <ul>
          {accountSections.map((s) => (
            <li key={s.id}>
              <a href={s.id === "profile" ? "#profile" : `#${s.id}`} aria-current={s.id === active ? "page" : undefined}>
                {t(s.labelKey)}
              </a>
            </li>
          ))}
        </ul>
      </nav>
      <main id="main">
        {active === "profile" ? (
          <ProfileScreen getCsrfToken={session.getCsrfToken} />
        ) : active === "password" ? (
          <PasswordScreen getCsrfToken={session.getCsrfToken} />
        ) : active === "consents" ? (
          <ConsentsScreen getCsrfToken={session.getCsrfToken} />
        ) : active === "login-history" ? (
          <LoginHistoryScreen getCsrfToken={session.getCsrfToken} />
        ) : active === "mfa" ? (
          <MfaScreen getCsrfToken={session.getCsrfToken} />
        ) : active === "sessions" ? (
          <SessionsScreen getCsrfToken={session.getCsrfToken} />
        ) : active === "linked-accounts" ? (
          <LinkedAccountsScreen getCsrfToken={session.getCsrfToken} />
        ) : active === "data-export" ? (
          <DataExportScreen getCsrfToken={session.getCsrfToken} />
        ) : active === "account-deletion" ? (
          <DeletionScreen getCsrfToken={session.getCsrfToken} />
        ) : (
          <p>{t("account.sectionUnavailable")}</p>
        )}
      </main>
    </ErrorBoundary>
  );
}
