// FR-CON-002: navigation derived from the effective permission set returned by
// GET /admin/v1/me/capabilities (spec 013 contract). A route the caller cannot
// use does not exist in the UI. The server stays the sole authority.
export interface ConsoleRoute {
  id: string;
  path: string;
  labelKey: string;
  /** `x-required-permission` from the API operations this screen uses. */
  capability: string;
  /** Its operations are the platform's: only a platform caller may use them, whatever the permission says elsewhere. */
  platformOnly?: boolean;
}

// Permission ids are verbatim from specs/013-authorization/contracts/permission-catalogue.md.
export const consoleRoutes: readonly ConsoleRoute[] = [
  { id: "dashboard", path: "/", labelKey: "nav.dashboard", capability: "platform.stats.read", platformOnly: true },
  { id: "organizations", path: "/organizations", labelKey: "nav.organizations", capability: "organization.read", platformOnly: true },
  { id: "admins", path: "/admins", labelKey: "nav.platformAdmins", capability: "platform.admin.read", platformOnly: true },
  { id: "users", path: "/users", labelKey: "nav.users", capability: "user.read" },
  { id: "settings", path: "/settings", labelKey: "nav.settings", capability: "organization.settings.read" },
  { id: "units", path: "/units", labelKey: "nav.units", capability: "unit.read" },
  { id: "groups", path: "/groups", labelKey: "nav.groups", capability: "group.read" },
  { id: "applications", path: "/applications", labelKey: "nav.applications", capability: "app.read" },
  { id: "resources", path: "/resources", labelKey: "nav.resources", capability: "resource.read" },
  { id: "scopes", path: "/scopes", labelKey: "nav.scopes", capability: "scope.read" },
  { id: "roles", path: "/roles", labelKey: "nav.roles", capability: "role.read" },
  { id: "identity-providers", path: "/identity-providers", labelKey: "nav.identityProviders", capability: "idp.read" },
  { id: "sessions", path: "/sessions", labelKey: "nav.sessions", capability: "session.read" },
  { id: "keys", path: "/keys", labelKey: "nav.keys", capability: "key.read" },
  { id: "notifications", path: "/notifications", labelKey: "nav.notifications", capability: "notification.settings.read" },
  { id: "audit", path: "/audit", labelKey: "nav.audit", capability: "audit.read" },
];

/** The screens that exist. A route without a screen is not offered, so the menu never promises what is not built. */
const builtScreens: ReadonlySet<string> = new Set(["dashboard", "organizations", "users", "settings", "applications", "resources", "scopes", "audit", "roles", "admins", "keys", "notifications", "units", "groups", "identity-providers"]);

/** `capabilities`: everything the caller may do here. `platformCapabilities`: what they may do as a platform caller (empty on a tenant's host). */
export function visibleRoutes(capabilities: readonly string[], platformCapabilities: readonly string[]): ConsoleRoute[] {
  const all = new Set(capabilities);
  const platform = new Set(platformCapabilities);
  return consoleRoutes.filter((r) => builtScreens.has(r.id) && (r.platformOnly === true ? platform : all).has(r.capability));
}
