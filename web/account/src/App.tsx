// FR-ACC-001 shell: session via /bff/user, section navigation.
import { useEffect, type ReactNode } from "react";
import { ErrorBoundary } from "./ErrorBoundary.js";
import { accountSections } from "./sections.js";
import { redirectToLogin, useSession } from "./session.js";

export function App(): ReactNode {
  const session = useSession();

  useEffect(() => {
    if (session.status === "unauthenticated") {
      redirectToLogin();
    }
  }, [session.status]);

  if (session.status === "loading") {
    return <p aria-busy="true">Loading…</p>;
  }
  if (session.status === "unauthenticated") {
    return <p>Redirecting to sign-in…</p>;
  }
  if (session.status === "error") {
    const p = session.problem!;
    return (
      <div role="alert">
        <p>{p.title}</p>
        {p.correlationId !== undefined && (
          <p>
            Error reference: <code>{p.correlationId}</code>
          </p>
        )}
      </div>
    );
  }

  const user = session.user!;
  const activeId = currentSectionId();

  return (
    <ErrorBoundary>
      <nav aria-label="Account sections">
        <ul>
          {accountSections.map((s) => (
            <li key={s.id} aria-current={s.id === activeId ? "page" : undefined}>
              <a href={s.id === "profile" ? "/account/" : `/account/#${s.id}`}>{s.labelKey}</a>
            </li>
          ))}
        </ul>
      </nav>
      <main id="main">
        <p>Signed in as {user.displayName}. Sections arrive with the backend milestones.</p>
      </main>
    </ErrorBoundary>
  );
}

function currentSectionId(): string {
  const hash = window.location.hash.replace(/^#/, "");
  return hash.length > 0 ? hash : "profile";
}
