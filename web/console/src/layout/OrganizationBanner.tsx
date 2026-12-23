// FR-CON-003: explicit organization context banner. Every screen shows which organization is
// being administered; organization is never taken from a request body.
import type { BffUser } from "../app/session.js";

export function OrganizationBanner({ user }: { user: BffUser }) {
  return (
    <div role="status" className="organization-banner" data-organization-id={user.organization.id}>
      Administering organization: <strong>{user.organization.name}</strong> — signed in as {user.displayName}.{" "}
      <a href="/bff/logout">Sign out</a>
    </div>
  );
}
