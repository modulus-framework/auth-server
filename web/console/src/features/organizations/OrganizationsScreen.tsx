// Organizations screen (FR-CON-004, M1): semantic table, cursor pagination (limit/cursor/
// nextCursor), problem-details surfaced with correlation id.
import { SystemClientSecrets } from "./SystemClientSecrets.js";
import { parseProblem } from "@synvro/shared/problem-details";
import { retryOnceOnCsrfInvalid, runWithStepUp } from "@synvro/shared/step-up";
import { useEffect, useMemo, useState, type ReactNode } from "react";
import { CreateOrganization, ImportOrganization, OwnerInvitation, ReservedSlugs } from "./OrganizationAdmin.js";
import { OrganizationSafeguards } from "./OrganizationSafeguards.js";
import { PageHeader } from "../../ui/PageHeader.js";
import { StatusBadge } from "../../ui/StatusBadge.js";
import { ConfirmDialog } from "../../ui/ConfirmDialog.js";
import { SignOutEveryone } from "../settings/SignOutEveryone.js";
import { TenantKeys } from "./TenantKeys.js";
import { createProxiedAdminOrganizationsClient } from "../../lib/adminClient.js";
import type { CsrfProvider } from "@synvro/shared/api";

/** Which action each state allows (state-machines.md), and the permission it needs. Suspend has its own button. */
const LIFECYCLE = [
  { verb: "activate", label: "Activate", from: ["Suspended", "Archived"], permission: "organization.suspend", body: "The organization can be used again." },
  { verb: "archive", label: "Archive", from: ["Suspended"], permission: "organization.archive", body: "It becomes read-only and nobody can sign in." },
  { verb: "delete", label: "Delete", from: ["Archived"], permission: "organization.delete", body: "Its data is erased after the grace period." },
  { verb: "restore", label: "Restore", from: ["PendingDeletion"], permission: "organization.restore", body: "It returns to Archived." },
] as const;

type OrganizationsClient = ReturnType<typeof createProxiedAdminOrganizationsClient>;

interface Organization {
  id: string;
  slug: string;
  name: string;
  status: string;
  primaryHostname: string;
}

interface OrganizationsPage {
  items: Organization[];
  nextCursor?: string | null;
}

const PAGE_SIZE = 25;

export interface OrganizationsScreenProps {
  getCsrfToken: CsrfProvider;
  /** Re-authentication (step-up); defaults to the BFF login redirect. */
  reauthenticate?: () => Promise<void>;
  /** Re-fetch the session (new CSRF token) after csrf.invalid. */
  refreshSession?: () => Promise<void>;
  /** The caller's platform permissions. */
  capabilities?: readonly string[];
}

export function OrganizationsScreen({ getCsrfToken, reauthenticate = defaultReauthenticate, refreshSession = async () => undefined, capabilities = [] }: OrganizationsScreenProps): ReactNode {
  const [safeguards, setSafeguards] = useState<Organization | null>(null);
  const [secretsOf, setSecretsOf] = useState<Organization | null>(null);
  const [signOutOf, setSignOutOf] = useState<Organization | null>(null);
  const [keysOf, setKeysOf] = useState<Organization | null>(null);
  const [invitation, setInvitation] = useState<Organization | null>(null);
  const [tool, setTool] = useState<"import" | "slugs" | null>(null);
  const [creating, setCreating] = useState(false);
  const [action, setAction] = useState<(typeof LIFECYCLE)[number] | null>(null);
  const [page, setPage] = useState<OrganizationsPage | null>(null);
  const [confirmOrganization, setConfirmOrganization] = useState<Organization | null>(null);
  const [reason, setReason] = useState("");
  const [busy, setBusy] = useState(false);
  const [cursor, setCursor] = useState<string | null>(null);
  const [cursors, setCursors] = useState<string[]>([]); // stack for "previous"
  const [problem, setProblem] = useState<{ title: string; correlationId?: string } | null>(null);

  const client: OrganizationsClient = useMemo(() => createProxiedAdminOrganizationsClient({ getCsrfToken }), [getCsrfToken]);

  useEffect(() => {
    let cancelled = false;
    void (async () => {
      const res = await client.GET("/admin/v1/organizations", {
        params: { query: { limit: PAGE_SIZE, ...(cursor ? { cursor } : {}) } },
      });
      if (cancelled) return;
      if (res.error !== undefined) {
        // openapi-fetch has already consumed and parsed the error body.
        const p = parseProblem(res.error ?? null, res.response.status, res.response.headers.get("retry-after") ?? undefined);
        setProblem({ title: p.title, ...(p.correlationId !== undefined ? { correlationId: p.correlationId } : {}) });
        return;
      }
      setPage((res.data ?? { items: [] }) as OrganizationsPage);
    })();
    return () => {
      cancelled = true;
    };
  }, [client, cursor]);

  const reload = async (): Promise<void> => {
    const res = await client.GET("/admin/v1/organizations", {
      params: { query: { limit: PAGE_SIZE, ...(cursor ? { cursor } : {}) } },
    });
    if (res.error === undefined) {
      setPage((res.data ?? { items: [] }) as OrganizationsPage);
    }
  };

  const transition = async (target: Organization, verb: string): Promise<boolean> => {
    setProblem(null);
    setBusy(true);
    try {
      type SuspendResult = { ok: true; value: unknown } | { ok: false; response: Response; error: unknown };
      const op = async (): Promise<SuspendResult> => {
        const res = await client.POST(`/admin/v1/organizations/{organizationId}:${verb}` as "/admin/v1/organizations/{organizationId}:suspend", {
          params: { path: { organizationId: target.id } },
          body: { reason },
        } as unknown as Parameters<typeof client.POST>[1]);
        if (res.error === undefined) {
          return { ok: true, value: res.data };
        }
        // openapi-fetch has consumed the error body; carry the parsed error along.
        return { ok: false, response: res.response, error: res.error };
      };
      const result = await runWithStepUp(() => retryOnceOnCsrfInvalid(op, refreshSession), reauthenticate);
      if (result.ok) {
        await reload();
        return true;
      }
      // step_up_required / csrf.invalid keep the dialog open for the retry;
      // other problems surface in the main area.
      const p = parseProblem(result.error ?? null, result.response.status, result.response.headers.get("retry-after") ?? undefined);
      if (p.code === "auth.step_up_required" || p.code === "csrf.invalid") {
        return false;
      }
      setProblem({ title: p.title, ...(p.correlationId !== undefined ? { correlationId: p.correlationId } : {}) });
      return true;
    } finally {
      setBusy(false);
    }
  };

  const alert = problem !== null && (
    <div role="alert">
      <p>{problem.title}</p>
      {problem.correlationId !== undefined && (
        <p>
          Error reference: <code>{problem.correlationId}</code>
        </p>
      )}
    </div>
  );

  if (page === null) {
    return alert || <p aria-busy="true">Loading…</p>;
  }
  const shared = { getCsrfToken, reauthenticate, refreshSession };

  const goToNext = () => {
    if (page.nextCursor) {
      setCursors((stack) => [...stack, cursor ?? ""]);
      setCursor(page.nextCursor);
    }
  };
  const goToPrevious = () => {
    const stack = [...cursors];
    const last = stack.pop();
    setCursors(stack);
    setCursor(last === "" || last === undefined ? null : last);
  };

  const list = () => {
    setKeysOf(null);
    setSignOutOf(null);
    setSecretsOf(null);
    setInvitation(null);
    setSafeguards(null);
    setTool(null);
    setCreating(false);
  };
  const about = keysOf ?? signOutOf ?? secretsOf ?? invitation ?? safeguards;
  const title = about !== null ? about.name : creating ? "New organization" : tool === "import" ? "Import configuration" : tool === "slugs" ? "Reserved slugs" : null;

  return (
    <section aria-labelledby="organizations-heading">
      {title !== null ? (
        <PageHeader id="organizations-heading" title={title} back={{ label: "Organizations", onClick: list }} />
      ) : (
        <PageHeader
          id="organizations-heading"
          title="Organizations"
          description="Each organization has its own people, applications and signing keys."
          actions={
            <>
              {capabilities.includes("organization.config.import") && (
                <button type="button" onClick={() => setTool("import")}>
                  Import configuration
                </button>
              )}
              {capabilities.includes("platform.reserved_slugs.manage") && (
                <button type="button" onClick={() => setTool("slugs")}>
                  Reserved slugs
                </button>
              )}
              {capabilities.includes("organization.create") && (
                <button type="button" className="primary" onClick={() => setCreating(true)}>
                  New organization
                </button>
              )}
            </>
          }
        />
      )}
      {alert}
      {title === null && (
        <>
          <table>
            <caption className="sr-only">Organizations in this platform</caption>
            <thead>
              <tr>
                <th scope="col">Name</th>
                <th scope="col">Hostname</th>
                <th scope="col">Status</th>
                <th scope="col">Actions</th>
              </tr>
            </thead>
            <tbody>
              {page.items.map((organization) => (
                <tr key={organization.id}>
                  <td>{organization.name}</td>
                  <td>{organization.primaryHostname}</td>
                  <td>
                    <StatusBadge status={organization.status} />
                  </td>
                  <td>
                    {capabilities.includes("platform.client_secret.rotate") && (
                      <button type="button" aria-label={`Client secrets of ${organization.name}`} onClick={() => setSecretsOf(organization)}>
                        Client secrets
                      </button>
                    )}
                    {organization.slug !== "platform" && capabilities.includes("key.read_tenant") && (
                      <button type="button" aria-label={`Keys of ${organization.name}`} onClick={() => setKeysOf(organization)}>
                        Keys
                      </button>
                    )}
                    {organization.slug !== "platform" && capabilities.includes("session.revoke_tenant") && (
                      <button type="button" aria-label={`Sign out everyone in ${organization.name}`} onClick={() => setSignOutOf(organization)}>
                        Sign out everyone
                      </button>
                    )}
                    {organization.slug !== "platform" && capabilities.some((c) => c === "organization.legal_hold.manage" || c.startsWith("organization.owner_recovery.")) && (
                      <button type="button" aria-label={`Hold and recovery for ${organization.name}`} onClick={() => setSafeguards(organization)}>
                        Hold and recovery
                      </button>
                    )}
                    {organization.slug !== "platform" &&
                      LIFECYCLE.filter((l) => (l.from as readonly string[]).includes(organization.status) && capabilities.includes(l.permission)).map((l) => (
                        <button
                          key={l.verb}
                          type="button"
                          aria-label={`${l.label} ${organization.name}`}
                          onClick={() => {
                            setReason("");
                            setAction(l);
                            setConfirmOrganization(organization);
                          }}
                        >
                          {l.label}
                        </button>
                      ))}
                    {organization.slug !== "platform" && capabilities.includes("organization.create") && (
                      <button type="button" aria-label={`Owner invitation for ${organization.name}`} onClick={() => setInvitation(organization)}>
                        Owner invitation
                      </button>
                    )}
                    {organization.status === "Active" && organization.slug !== "platform" && (
                      <button
                        type="button"
                        onClick={() => {
                          setReason("");
                          setAction(null);
                          setConfirmOrganization(organization);
                        }}
                      >
                        Suspend
                      </button>
                    )}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
          <nav aria-label="Pagination">
            {cursors.length > 0 && (
              <button type="button" onClick={goToPrevious}>
                Previous
              </button>
            )}
            {page.nextCursor !== null && page.nextCursor !== undefined && (
              <button type="button" onClick={goToNext}>
                Next
              </button>
            )}
          </nav>
        </>
      )}
      {confirmOrganization !== null && (
        <ConfirmDialog
          open={true}
          onOpenChange={(open) => {
            if (!open) setConfirmOrganization(null);
          }}
          title={`${action?.label ?? "Suspend"} ${confirmOrganization.name}`}
          body={action?.body ?? "All authentication for this organization will be refused, and everyone in it is signed out; they sign in again after it is activated."}
          confirmationText={confirmOrganization.slug}
          confirmLabel={action?.label ?? "Suspend"}
          extraField={{ label: "Reason", value: reason, onValueChange: setReason, required: true }}
          onConfirm={() => transition(confirmOrganization, action?.verb ?? "suspend")}
        />
      )}
      {keysOf !== null && (
        <section aria-label={`Keys panel for ${keysOf.name}`}>
          <TenantKeys key={keysOf.id} organizationId={keysOf.id} organizationName={keysOf.name} canRevoke={capabilities.includes("key.revoke_tenant")} getCsrfToken={getCsrfToken} refreshSession={refreshSession} reauthenticate={reauthenticate} />
        </section>
      )}
      {signOutOf !== null && (
        <section aria-label={`Sign out ${signOutOf.name}`}>
          <SignOutEveryone key={signOutOf.id} organizationId={signOutOf.id} organizationName={signOutOf.name} ownOrganization={false} getCsrfToken={getCsrfToken} refreshSession={refreshSession} reauthenticate={reauthenticate} />
        </section>
      )}
      {secretsOf !== null && <SystemClientSecrets key={secretsOf.id} organization={secretsOf} {...shared} close={list} />}
      {invitation !== null && <OwnerInvitation key={invitation.id} organization={invitation} {...shared} close={list} />}
      {creating && (
        <CreateOrganization
          {...shared}
          created={() => {
            void reload();
          }}
        />
      )}
      {tool === "import" && <ImportOrganization {...shared} created={() => void reload()} />}
      {tool === "slugs" && <ReservedSlugs {...shared} />}
      {safeguards !== null && (
        <OrganizationSafeguards
          key={safeguards.id}
          organization={safeguards}
          capabilities={capabilities}
          getCsrfToken={getCsrfToken}
          reauthenticate={reauthenticate}
          refreshSession={refreshSession}
          close={list}
        />
      )}
    </section>
  );
}

/** Default step-up: send the user through BFF login (re-authentication). */
function defaultReauthenticate(): Promise<void> {
  return new Promise((resolve) => {
    window.location.assign(`/bff/login?returnTo=${encodeURIComponent(window.location.pathname)}&reauthenticate=true`);
    resolve();
  });
}
