// Console shell: BFF session, capability-driven navigation, organization banner.
import { useEffect, useState } from "react";
import { createTranslator, getCatalog } from "@synvro/shared/i18n";
import { ErrorBoundary } from "./ErrorBoundary.js";
import { visibleRoutes } from "./nav.js";
import { Sidebar } from "../layout/Sidebar.js";
import { TopBar } from "../layout/TopBar.js";
import { redirectToLogin, useSession, type BffUser, type Session } from "./session.js";
import { IdentityProvidersScreen } from "../features/identity-providers/IdentityProvidersScreen.js";
import { RolesScreen } from "../features/roles/RolesScreen.js";
import { ResourcesScreen } from "../features/resources/ResourcesScreen.js";
import { ScopesScreen } from "../features/scopes/ScopesScreen.js";
import { PlatformAdminsScreen } from "../features/platform-admins/PlatformAdminsScreen.js";
import { KeysScreen } from "../features/keys/KeysScreen.js";
import { NotificationsScreen } from "../features/email/NotificationsScreen.js";
import { OwnOrganization } from "../features/organizations/OrganizationAdmin.js";
import { OwnerRecoveryNotice } from "../features/organizations/OrganizationSafeguards.js";
import { AuditScreen } from "../features/audit/AuditScreen.js";
import { ApplicationsScreen } from "../features/applications/ApplicationsScreen.js";
import { DashboardScreen } from "../features/dashboard/DashboardScreen.js";
import { OrganizationsScreen } from "../features/organizations/OrganizationsScreen.js";
import { PageHeader } from "../ui/PageHeader.js";
import { SettingsScreen } from "../features/settings/SettingsScreen.js";
import { SignOutEveryone } from "../features/settings/SignOutEveryone.js";
import { UsersScreen } from "../features/users/UsersScreen.js";
import { UnitsScreen } from "../features/units/UnitsScreen.js";
import { GroupsScreen } from "../features/groups/GroupsScreen.js";

export function App() {
  const session = useSession();
  const [hash, setHash] = useState(() => window.location.hash);

  useEffect(() => {
    const onHashChange = () => setHash(window.location.hash);
    window.addEventListener("hashchange", onHashChange);
    return () => window.removeEventListener("hashchange", onHashChange);
  }, []);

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
  const routes = visibleRoutes(user.capabilities, user.platformCapabilities);
  // A screen the caller was not offered cannot be opened by address either (FR-CON-002): the first permitted one is shown instead.
  const asked = currentRouteId(hash);
  const routeId = (routes.find((r) => r.id === asked) ?? routes[0])?.id;
  const t = createTranslator(getCatalog("en"));

  return (
    <ErrorBoundary>
      <TopBar user={user} />
      <Sidebar routes={routes} current={routeId} label={t} />
      <main id="main">{routeId === undefined ? <p>This account has no administrative access.</p> : renderScreen(routeId, user, session)}</main>
    </ErrorBoundary>
  );
}

/** R1 screens; the rest arrive with backend milestones M2+. */
function renderScreen(routeId: string, user: BffUser, { getCsrfToken, refreshSession }: Session) {
  switch (routeId) {
    case "organizations":
      return <OrganizationsScreen getCsrfToken={getCsrfToken} refreshSession={refreshSession} capabilities={user.platformCapabilities} />;
    case "settings":
      return (
        <>
          <PageHeader title="Settings" description="How people sign in to this organization, and the organization itself." />
          {user.capabilities.includes("organization.owner_recovery.cancel") && user.platformCapabilities.length === 0 && (
            <OwnerRecoveryNotice getCsrfToken={getCsrfToken} refreshSession={refreshSession} organizationId={user.organization.id} />
          )}
          <OwnOrganization
            getCsrfToken={getCsrfToken}
            refreshSession={refreshSession}
            organizationId={user.organization.id}
            canRename={user.capabilities.includes("organization.update")}
            canExport={user.capabilities.includes("organization.config.export")}
          />
          <SettingsScreen
            getCsrfToken={getCsrfToken}
            refreshSession={refreshSession}
            organizationId={user.organization.id}
            canUpdate={user.capabilities.includes("organization.settings.update")}
            isPlatform={user.platformCapabilities.length > 0}
          />
          {user.capabilities.includes("session.revoke_all") && (
            <SignOutEveryone getCsrfToken={getCsrfToken} refreshSession={refreshSession} organizationId={user.organization.id} organizationName={user.organization.name} />
          )}
        </>
      );
    case "roles":
      return <RolesScreen getCsrfToken={getCsrfToken} refreshSession={refreshSession} organizationId={user.organization.id} canManage={user.capabilities.includes("role.manage")} />;
    case "units":
      return <UnitsScreen getCsrfToken={getCsrfToken} refreshSession={refreshSession} organizationId={user.organization.id} capabilities={user.capabilities} />;
    case "groups":
      return <GroupsScreen getCsrfToken={getCsrfToken} refreshSession={refreshSession} organizationId={user.organization.id} capabilities={user.capabilities} />;
    case "admins":
      return (
        <PlatformAdminsScreen getCsrfToken={getCsrfToken} refreshSession={refreshSession} canManage={user.capabilities.includes("platform.admin.manage")} />
      );
    case "keys":
      return (
        <KeysScreen
          getCsrfToken={getCsrfToken}
          refreshSession={refreshSession}
          organizationId={user.organization.id}
          canRotate={user.capabilities.includes("key.rotate")}
          canRevoke={user.capabilities.includes("key.revoke")}
          canSignOutAll={user.capabilities.includes("session.revoke_all")}
          platform={user.platformCapabilities.length > 0}
        />
      );
    case "notifications":
      return (
        <NotificationsScreen
          getCsrfToken={getCsrfToken}
          refreshSession={refreshSession}
          organizationId={user.organization.id}
          canSaveSettings={user.capabilities.includes("notification.settings.update")}
          canReadTemplates={user.capabilities.includes("notification.template.read")}
          canSaveTemplates={user.capabilities.includes("notification.template.update")}
          canReadDeliveries={user.capabilities.includes("notification.delivery.read")}
        />
      );
    case "audit":
      return <AuditScreen getCsrfToken={getCsrfToken} refreshSession={refreshSession} organizationId={user.organization.id} canVerify={user.capabilities.includes("audit.verify")} />;
    case "applications":
      return (
        <ApplicationsScreen
          getCsrfToken={getCsrfToken}
          refreshSession={refreshSession}
          organizationId={user.organization.id}
          canCreate={user.capabilities.includes("app.create")}
          canUpdate={user.capabilities.includes("app.update")}
          canRotate={user.capabilities.includes("app.secret.rotate")}
          canDelete={user.capabilities.includes("app.delete")}
          canAssign={user.capabilities.includes("app.assign")}
        />
      );
    case "resources":
      return (
        <ResourcesScreen
          getCsrfToken={getCsrfToken}
          refreshSession={refreshSession}
          organizationId={user.organization.id}
          canCreate={user.capabilities.includes("resource.create")}
          canUpdate={user.capabilities.includes("resource.update")}
          canDelete={user.capabilities.includes("resource.delete")}
        />
      );
    case "scopes":
      return (
        <ScopesScreen
          getCsrfToken={getCsrfToken}
          refreshSession={refreshSession}
          organizationId={user.organization.id}
          canCreate={user.capabilities.includes("scope.create")}
          canUpdate={user.capabilities.includes("scope.update")}
          canDelete={user.capabilities.includes("scope.delete")}
        />
      );
    case "identity-providers":
      return <IdentityProvidersScreen getCsrfToken={getCsrfToken} refreshSession={refreshSession} organizationId={user.organization.id} canManage={user.capabilities.includes("idp.manage")} />;
    case "users":
      return <UsersScreen getCsrfToken={getCsrfToken} refreshSession={refreshSession} organizationId={user.organization.id} capabilities={user.capabilities} />;
    default:
      return (
        <>
          <DashboardScreen getCsrfToken={getCsrfToken} />
          <p>Signed in as {user.displayName}.</p>
        </>
      );
  }
}

/** Route id from the URL hash; defaults to the dashboard. */
function currentRouteId(hash: string): string {
  const id = hash.replace(/^#/, "");
  return id.length > 0 ? id : "dashboard";
}
