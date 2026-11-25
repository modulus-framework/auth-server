// FR-CON-002: navigation derived from the effective permission set returned by
// GET /admin/v1/me/capabilities (spec 013 contract). A route the caller cannot
// use does not exist in the UI. The server stays the sole authority.
export interface ConsoleRoute {
  id: string;
  path: string;
  labelKey: string;
  /** `x-required-permission` from the API operations this screen uses. */
  capability: string;
}

// Permission ids are verbatim from specs/013-authorization/contracts/permission-catalogue.md.
export const consoleRoutes: readonly ConsoleRoute[] = [
  { id: "dashboard", path: "/", labelKey: "nav.dashboard", capability: "platform.stats.read" },
  { id: "organizations", path: "/organizations", labelKey: "nav.organizations", capability: "organization.read" },
  { id: "users", path: "/users", labelKey: "nav.users", capability: "user.read" },
  { id: "units", path: "/units", labelKey: "nav.units", capability: "unit.read" },
  { id: "applications", path: "/applications", labelKey: "nav.applications", capability: "app.read" },
  { id: "roles", path: "/roles", labelKey: "nav.roles", capability: "role.read" },
  { id: "idps", path: "/identity-providers", labelKey: "nav.identityProviders", capability: "idp.read" },
  { id: "sessions", path: "/sessions", labelKey: "nav.sessions", capability: "session.read" },
  { id: "keys", path: "/keys", labelKey: "nav.keys", capability: "key.read" },
  { id: "audit", path: "/audit", labelKey: "nav.audit", capability: "audit.read" },
];

/** The screens that exist. A route without a screen is not offered, so the menu never promises what is not built. */
const builtScreens: ReadonlySet<string> = new Set(["dashboard", "organizations", "users"]);

export function visibleRoutes(capabilities: readonly string[]): ConsoleRoute[] {
  const set = new Set(capabilities);
  return consoleRoutes.filter((r) => builtScreens.has(r.id) && set.has(r.capability));
}
