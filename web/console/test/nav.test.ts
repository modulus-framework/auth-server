// FR-CON-002: menu items and routes are generated from the effective permission set
// (GET /admin/v1/me/capabilities). A route the caller cannot use does not exist in the UI.
// Tag: FR=FR-CON-002
import { describe, expect, it } from "vitest";
import { consoleRoutes, visibleRoutes } from "../src/app/nav.js";

describe("visibleRoutes [FR=FR-CON-002]", () => {
  it("shows only routes backed by a capability the caller has", () => {
    const routes = visibleRoutes(["platform.stats.read", "user.read"], ["platform.stats.read", "user.read"]);
    const ids = routes.map((r) => r.id);
    expect(ids).toContain("dashboard");
    expect(ids).toContain("users");
    expect(ids).not.toContain("organizations");
    expect(ids).not.toContain("keys");
  });

  it("lists no screen that does not exist yet, whatever the caller may do", () => {
    const everything = consoleRoutes.map((r) => r.capability);

    expect(visibleRoutes(everything, everything).map((r) => r.id)).toEqual(["dashboard", "organizations", "admins", "users", "settings", "units", "groups", "applications", "resources", "scopes", "roles", "identity-providers", "keys", "notifications", "audit"]);
  });

  // The menu links to `#<path>` and the shell looks the screen up by `#<id>`: the two have to be the same word, or the link opens nothing.
  it("links every screen by the name the shell looks it up with", () => {
    for (const route of consoleRoutes.filter((r) => r.id !== "dashboard")) expect(route.path).toBe(`/${route.id}`);
  });

  it("returns no routes for an empty capability set", () => {
    expect(visibleRoutes([], [])).toHaveLength(0);
  });

  // AS-CON-10: listing organizations and platform statistics are the platform's. A tenant owner holds organization.read for their own organization only.
  it("offers a tenant administrator no screen that only the platform may use [AS=AS-CON-10]", () => {
    const tenantOwner = ["organization.read", "organization.settings.read", "organization.settings.update", "platform.stats.read", "user.read"];

    expect(visibleRoutes(tenantOwner, []).map((r) => r.id)).toEqual(["users", "settings"]);
  });

  it("every declared route requires a capability", () => {
    for (const route of consoleRoutes) {
      expect(route.capability).toMatch(/^[a-z]+(\.[a-z_]+)+$/);
    }
  });
});
