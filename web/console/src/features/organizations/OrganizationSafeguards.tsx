// Legal hold and owner recovery (FR-CON-004, spec 001): actions of the platform on one organization, and the notice with which its current owners can stop a recovery.
// The server enforces the approvals and the waiting period; this only shows them.
import { createAdminOrganizationsClient, type CsrfProvider } from "@synvro/shared/api";
import { parseProblem } from "@synvro/shared/problem-details";
import { retryOnceOnCsrfInvalid, runWithStepUp, type OperationResult } from "@synvro/shared/step-up";
import { useCallback, useEffect, useMemo, useState, type FormEvent, type ReactNode } from "react";
import { rewriteToBff } from "../../lib/adminClient.js";
import { ConfirmDialog } from "../../ui/ConfirmDialog.js";

interface Common {
  getCsrfToken: CsrfProvider;
  reauthenticate?: () => Promise<void>;
  refreshSession?: () => Promise<void>;
}

async function signInAgain(): Promise<void> {
  window.location.assign(`/bff/login?returnTo=${encodeURIComponent(window.location.pathname)}&reauthenticate=true`);
}

export function useApi({ getCsrfToken, reauthenticate = signInAgain, refreshSession = async () => undefined }: Common) {
  const client = useMemo(
    () => createAdminOrganizationsClient({ getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff((input, init) => globalThis.fetch(input, init)) }),
    [getCsrfToken],
  );
  const [failure, setFailure] = useState<{ title: string; correlationId?: string } | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const fail = useCallback((error: unknown, status: number): void => {
    const p = parseProblem(error, status);
    setFailure({ title: p.title, ...(p.correlationId !== undefined ? { correlationId: p.correlationId } : {}) });
  }, []);

  async function change(call: () => Promise<{ data?: unknown; error?: unknown; response: Response }>, done: string): Promise<{ data: unknown; response: Response } | false> {
    setFailure(null);
    setNotice(null);
    try {
      const operation = async (): Promise<OperationResult<{ data: unknown; response: Response }>> => {
        const { data, error, response } = await call();
        return response.ok ? { ok: true, value: { data, response } } : { ok: false, response, error };
      };
      const result = await runWithStepUp(() => retryOnceOnCsrfInvalid(operation, refreshSession), reauthenticate);
      if (result.ok) {
        setNotice(done);
        return result.value;
      }
      fail(result.error, result.response.status);
    } catch {
      fail(null, 0);
    }
    return false;
  }

  const messages = (
    <>
      {notice !== null && <p role="status">{notice}</p>}
      {failure !== null && (
        <div role="alert">
          <p>{failure.title}</p>
          {failure.correlationId !== undefined && (
            <p>
              Error reference: <code>{failure.correlationId}</code>
            </p>
          )}
        </div>
      )}
    </>
  );
  return { client, change, fail, messages };
}

type Client = ReturnType<typeof createAdminOrganizationsClient>;
type Hold = { held: boolean; reason?: string };
type Recovery = NonNullable<Awaited<ReturnType<typeof listRecoveries>>["data"]>["items"][number];
const listRecoveries = (client: Client, organizationId: string) => client.GET("/admin/v1/organizations/{organizationId}/owner-recoveries", { params: { path: { organizationId } } });

export interface OrganizationSafeguardsProps extends Common {
  organization: { id: string; slug: string; name: string };
  capabilities: readonly string[];
  close: () => void;
}

export function OrganizationSafeguards(props: OrganizationSafeguardsProps): ReactNode {
  const { organization, capabilities, close } = props;
  const { client, change, fail, messages } = useApi(props);
  const canHold = capabilities.includes("organization.legal_hold.manage");
  const canRequest = capabilities.includes("organization.owner_recovery.request");
  const canApprove = capabilities.includes("organization.owner_recovery.approve");
  const [hold, setHold] = useState<Hold | null>(null);
  const [holdReason, setHoldReason] = useState("");
  const [recoveries, setRecoveries] = useState<Recovery[]>([]);
  const [request, setRequest] = useState({ ownerEmail: "", reason: "", ticketReference: "" });
  const [pending, setPending] = useState<{ title: string; body: string; label: string; run: () => Promise<unknown> } | null>(null);
  const organizationId = organization.id;
  const path = { path: { organizationId } };

  const load = useCallback(async (): Promise<void> => {
    try {
      const current = await client.GET("/admin/v1/organizations/{organizationId}/legal-hold", { params: { path: { organizationId } } });
      if (current.data !== undefined) setHold(current.data);
      else fail(current.error, current.response.status);
      if (canApprove) {
        const list = await listRecoveries(client, organizationId);
        if (list.data !== undefined) setRecoveries(list.data.items);
        else fail(list.error, list.response.status);
      }
    } catch {
      fail(null, 0);
    }
  }, [client, organizationId, canApprove, fail]);

  useEffect(() => {
    void load();
  }, [load]);

  function changeHold(event: FormEvent): void {
    event.preventDefault();
    const held = hold?.held === true;
    const body = { reason: holdReason };
    setPending({
      title: held ? `Release the hold on ${organization.name}?` : `Place a legal hold on ${organization.name}?`,
      body: held ? "Its data may be erased again once due." : "Nothing of it is erased while the hold lasts.",
      label: held ? "Release hold" : "Place hold",
      run: async () => {
        const done = await change(
          () =>
            held
              ? client.POST("/admin/v1/organizations/{organizationId}/legal-hold:release", { params: path, body })
              : client.PUT("/admin/v1/organizations/{organizationId}/legal-hold", { params: path, body }),
          held ? "Hold released." : "Hold placed.",
        );
        if (done) {
          setHold(held ? { held: false } : { held: true, reason: holdReason });
          setHoldReason("");
        }
      },
    });
  }

  async function requestRecovery(event: FormEvent): Promise<void> {
    event.preventDefault();
    const key = crypto.randomUUID();
    const done = await change(
      () => client.POST("/admin/v1/organizations/{organizationId}/owner-recoveries", { params: { path: { organizationId }, header: { "Idempotency-Key": key } }, body: request }),
      "Recovery requested.",
    );
    if (done) {
      setRequest({ ownerEmail: "", reason: "", ticketReference: "" });
      await load();
    }
  }

  const field = (name: keyof typeof request, label: string, type = "text") => (
    <label>
      {label}
      <input type={type} required value={request[name]} onChange={(e) => setRequest({ ...request, [name]: e.target.value })} autoComplete="off" />
    </label>
  );

  return (
    <section aria-labelledby="safeguards-heading">
      <h3 id="safeguards-heading">Legal hold and owner recovery: {organization.name}</h3>
      {messages}
      {hold !== null && <p>{hold.held ? `Legal hold: ${hold.reason ?? ""}` : "No legal hold."}</p>}
      {canHold && hold !== null && (
        <form onSubmit={changeHold}>
          <label>
            Reason for the hold change
            <input value={holdReason} onChange={(e) => setHoldReason(e.target.value)} required maxLength={500} />
          </label>
          <button type="submit">{hold.held ? "Release legal hold" : "Place legal hold"}</button>
        </form>
      )}
      {canApprove && recoveries.length > 0 && (
        <ul>
          {recoveries.map((r) => (
            <li key={r.id}>
              {r.status}: {r.ownerEmail ?? "address removed"} (ticket {r.ticketReference}, {r.approvedBy?.length ?? 0} approvals){" "}
              {r.status === "AwaitingApproval" && (
                <button
                  type="button"
                  aria-label={`Approve recovery for ${r.ownerEmail ?? r.id}`}
                  onClick={() =>
                    setPending({
                      title: "Approve this owner recovery?",
                      body: `${r.ownerEmail ?? "The address"} would become an owner of ${organization.name}.`,
                      label: "Approve",
                      run: async () => {
                        if (await change(() => client.POST("/admin/v1/organizations/{organizationId}/owner-recoveries/{recoveryId}:approve", { params: { path: { organizationId, recoveryId: r.id! } } }), "Recovery approved.")) await load();
                      },
                    })
                  }
                >
                  Approve
                </button>
              )}
            </li>
          ))}
        </ul>
      )}
      {canRequest && (
        <form onSubmit={(e) => void requestRecovery(e)}>
          {field("ownerEmail", "New owner's email", "email")}
          {field("reason", "Why")}
          {field("ticketReference", "Ticket reference")}
          <button type="submit">Request recovery</button>
        </form>
      )}
      <button type="button" onClick={close}>
        Close
      </button>
      {pending !== null && (
        <ConfirmDialog
          open
          onOpenChange={(open) => {
            if (!open) setPending(null);
          }}
          title={pending.title}
          body={pending.body}
          confirmationText={organization.slug}
          confirmLabel={pending.label}
          onConfirm={() => {
            void pending.run();
          }}
        />
      )}
    </section>
  );
}

/** For the organization's own owners: an open recovery, if any, and the way to stop it. Anything else shows nothing. */
export function OwnerRecoveryNotice(props: Common & { organizationId: string }): ReactNode {
  const { organizationId } = props;
  const { client, change, messages } = useApi(props);
  const [open, setOpen] = useState<{ id: string; email: string } | null>(null);
  const [confirming, setConfirming] = useState(false);

  useEffect(() => {
    void (async () => {
      try {
        const { data } = await client.GET("/admin/v1/organizations/{organizationId}/owner-recovery", { params: { path: { organizationId } } });
        if (data !== undefined && (data.status === "AwaitingApproval" || data.status === "Waiting" || data.status === "Invited")) setOpen({ id: data.id!, email: data.ownerEmail ?? "an address" });
      } catch {
        // No notice rather than a broken screen; the owners are also told by mail.
      }
    })();
  }, [client, organizationId]);

  return (
    <>
      {messages}
      {open !== null && (
        <section aria-labelledby="recovery-heading">
          <h3 id="recovery-heading">Owner recovery in progress</h3>
          <p>The platform has been asked to make {open.email} an owner of this organization. If you did not expect this, cancel it.</p>
          <button type="button" onClick={() => setConfirming(true)}>
            Cancel this recovery
          </button>
        </section>
      )}
      {confirming && open !== null && (
        <ConfirmDialog
          open
          onOpenChange={(o) => {
            if (!o) setConfirming(false);
          }}
          title="Cancel the owner recovery?"
          body={`${open.email} will not become an owner.`}
          confirmationText="cancel"
          confirmLabel="Cancel recovery"
          cancelLabel="Keep it"
          onConfirm={() => {
            void change(() => client.POST("/admin/v1/organizations/{organizationId}/owner-recovery/{recoveryId}:cancel", { params: { path: { organizationId, recoveryId: open.id } } }), "The recovery is cancelled.").then((done) => {
              if (done) setOpen(null);
            });
          }}
        />
      )}
    </>
  );
}
