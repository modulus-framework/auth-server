// FR-CON-003: every screen says which organization is being administered. It is taken from the session, never from a request.
import type { ReactNode } from "react";
import type { BffUser } from "../app/session.js";

export function TopBar({ user }: { user: BffUser }): ReactNode {
  const platform = user.platformCapabilities.length > 0;
  return (
    <header className="topbar">
      <p className="brand">
        <svg viewBox="0 0 24 24" aria-hidden="true" focusable="false">
          <path d="M12 2l8 3.500v6c0 5-3.400 8.700-8 10.500-4.600-1.800-8-5.500-8-10.500v-6z" />
          <path className="brand-key" d="M12 8.500a2.200 2.200 0 011 4.200V16h-2v-3.300a2.200 2.200 0 011-4.200z" />
        </svg>
        Synvro Identity
      </p>
      <div role="status" className={platform ? "org-chip platform" : "org-chip"} data-organization-id={user.organization.id}>
        <span className="monogram" aria-hidden="true">
          {user.organization.name.slice(0, 1).toUpperCase()}
        </span>
        <span>
          Administering organization: <strong>{user.organization.name}</strong>
        </span>
      </div>
      <div className="account">
        <span className="who">{user.displayName}</span>
        <a href="/bff/logout">Sign out</a>
      </div>
    </header>
  );
}
