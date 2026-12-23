// Signing keys (FR-CON-004, spec 006): metadata only, rotation and emergency revocation. No key material ever reaches the browser.
import { createAdminKeysClient, type AdminKeysPaths, type CsrfProvider } from "@synvro/shared/api";
import { parseProblem } from "@synvro/shared/problem-details";
import { retryOnceOnCsrfInvalid, runWithStepUp, type OperationResult } from "@synvro/shared/step-up";
import { useCallback, useEffect, useMemo, useState, type ReactNode } from "react";
import { rewriteToBff } from "../../lib/adminClient.js";
import { ConfirmDialog } from "../../ui/ConfirmDialog.js";
import { PageHeader } from "../../ui/PageHeader.js";
import { StatusBadge } from "../../ui/StatusBadge.js";

type Key = AdminKeysPaths["/admin/v1/organizations/{organizationId}/keys"]["get"]["responses"]["200"]["content"]["application/json"]["items"][number];

export interface KeysScreenProps {
  organizationId: string;
  getCsrfToken: CsrfProvider;
  canRotate: boolean;
  canRevoke: boolean;
  /** Holds session.revoke_all: may sign everyone out when revoking a key (FR-KEY-004). */
  canSignOutAll?: boolean;
  /** The caller acts on the platform and these are the Platform Organization's own keys: revoking opens a request that a different platform owner approves (FR-KEY-004, AS-KEY-14, AS-KEY-15). */
  platform?: boolean;
  reauthenticate?: () => Promise<void>;
  refreshSession?: () => Promise<void>;
}

async function signInAgain(): Promise<void> {
  window.location.assign(`/bff/login?returnTo=${encodeURIComponent(window.location.pathname)}&reauthenticate=true`);
}

const day = (value?: string | null): string => value?.slice(0, 10) ?? "";

export function KeysScreen({ organizationId, getCsrfToken, canRotate, canRevoke, canSignOutAll = false, platform = false, reauthenticate = signInAgain, refreshSession = async () => undefined }: KeysScreenProps): ReactNode {
  const client = useMemo(
    () => createAdminKeysClient({ getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff((input, init) => globalThis.fetch(input, init)) }),
    [getCsrfToken],
  );
  const [keys, setKeys] = useState<Key[] | null>(null);
  const [failure, setFailure] = useState<{ title: string; correlationId?: string } | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [pending, setPending] = useState<{ rotate: true } | { rotate: false; kid: string } | { approve: true; kid: string; approvalId: string } | null>(null);
  const [requests, setRequests] = useState<{ approvalId: string; kid: string; requestedBy: string; expiresAt: string }[]>([]);
  const [requestKid, setRequestKid] = useState("");
  const [requestId, setRequestId] = useState("");
  const [reason, setReason] = useState("");
  const [signOutEveryone, setSignOutEveryone] = useState(false);

  const opened = (data: unknown): string => {
    const { approvalId, expiresAt } = data as { approvalId: string; expiresAt: string };
    return `A request to revoke the key is open: request id ${approvalId}. A different platform owner must approve it before ${expiresAt.slice(11, 16)} UTC; nothing is revoked yet.`;
  };

  const fail = (error: unknown, status: number): void => {
    const p = parseProblem(error, status);
    setFailure({ title: p.title, ...(p.correlationId !== undefined ? { correlationId: p.correlationId } : {}) });
  };

  const load = useCallback(async (): Promise<void> => {
    try {
      const { data, error, response } = await client.GET("/admin/v1/organizations/{organizationId}/keys", { params: { path: { organizationId } } });
      if (data === undefined) fail(error, response.status);
      else setKeys(data.items);
    } catch {
      fail(null, 0);
    }
  }, [client, organizationId]);

  const loadRequests = useCallback(async (): Promise<void> => {
    if (!platform || !canRevoke) return;
    try {
      const { data } = await client.GET("/admin/v1/organizations/{organizationId}/keys/revocation-requests", { params: { path: { organizationId } } });
      if (data !== undefined) setRequests(data.items);
    } catch {
      // The list is a convenience: the request id can still be typed.
    }
  }, [client, organizationId, platform, canRevoke]);

  useEffect(() => {
    void load();
    void loadRequests();
  }, [load, loadRequests]);

  async function change(call: () => Promise<{ data?: unknown; error?: unknown; response: Response }>, done: string | ((status: number, data: unknown) => string)): Promise<void> {
    setFailure(null);
    setNotice(null);
    try {
      const operation = async (): Promise<OperationResult<{ status: number; data: unknown }>> => {
        const { data, error, response } = await call();
        return response.ok ? { ok: true, value: { status: response.status, data } } : { ok: false, response, error };
      };
      const result = await runWithStepUp(() => retryOnceOnCsrfInvalid(operation, refreshSession), reauthenticate);
      if (!result.ok) {
        fail(result.error, result.response.status);
        return;
      }
      setNotice(typeof done === "string" ? done : done(result.value.status, result.value.data));
      await load();
      await loadRequests();
    } catch {
      fail(null, 0);
    }
  }

  return (
    <section aria-labelledby="keys-heading">
      <PageHeader
        id="keys-heading"
        title="Signing keys"
        description="The keys that sign and protect this organization's tokens."
        actions={
          keys !== null &&
          canRotate && (
            <button type="button" className="primary" onClick={() => setPending({ rotate: true })}>
              Rotate signing key
            </button>
          )
        }
      />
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
      {keys === null && failure === null && <p aria-busy="true">Loading…</p>}
      {keys !== null && (
        <div className="table-scroll" tabIndex={0} role="region" aria-label="Keys">
          <table>
            <caption className="sr-only">Keys of this organization</caption>
            <thead>
              <tr>
                <th scope="col">Key ID</th>
                <th scope="col">Algorithm</th>
                <th scope="col">State</th>
                <th scope="col">Active from</th>
                <th scope="col">Retires</th>
                <th scope="col">Actions</th>
              </tr>
            </thead>
            <tbody>
              {keys.map((k) => (
                <tr key={k.kid}>
                  <td>
                    <code>{k.kid}</code>
                  </td>
                  <td>{k.algorithm}</td>
                  <td>
                    <StatusBadge status={k.state} />
                  </td>
                  <td className="nowrap">{day(k.activateAt)}</td>
                  <td className="nowrap">{day(k.retireAt)}</td>
                  <td>
                    {canRevoke && (k.state === "Active" || k.state === "Retiring") && (
                      <button
                        type="button"
                        aria-label={`Revoke ${k.kid}`}
                        onClick={() => {
                          setReason("");
                          setSignOutEveryone(false);
                          setPending({ rotate: false, kid: k.kid });
                        }}
                      >
                        Revoke
                      </button>
                    )}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
      {keys !== null && platform && canRevoke && (
        <fieldset className="card">
          <legend>Requests to revoke a platform key</legend>
          <p>Revoking a key of the Platform Organization needs two platform owners. Revoke opens a request; a different platform owner approves it here within 15 minutes with the request id, or either of you cancels it.</p>
          {requests.length > 0 && (
            <table>
              <caption>Open requests</caption>
              <thead>
                <tr>
                  <th scope="col">Key ID</th>
                  <th scope="col">Asked by (user id)</th>
                  <th scope="col">Lapses (UTC)</th>
                  <th scope="col">Actions</th>
                </tr>
              </thead>
              <tbody>
                {requests.map((r) => (
                  <tr key={r.approvalId}>
                    <td>
                      <code>{r.kid}</code>
                    </td>
                    <td>
                      <code>{r.requestedBy}</code>
                    </td>
                    <td className="nowrap">{r.expiresAt.slice(11, 16)}</td>
                    <td>
                      <button
                        type="button"
                        aria-label={`Use the request for ${r.kid}`}
                        onClick={() => {
                          setRequestKid(r.kid);
                          setRequestId(r.approvalId);
                        }}
                      >
                        Use
                      </button>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}
          <label>
            Key
            <select value={requestKid} onChange={(event) => setRequestKid(event.target.value)}>
              <option value="">Choose a key</option>
              {keys.filter((k) => k.state === "Active" || k.state === "Retiring").map((k) => (
                <option key={k.kid} value={k.kid}>
                  {k.kid}
                </option>
              ))}
            </select>
          </label>{" "}
          <label>
            Request id
            <input value={requestId} onChange={(event) => setRequestId(event.target.value.trim())} spellCheck={false} />
          </label>{" "}
          <button type="button" disabled={requestKid === "" || requestId === ""} onClick={() => setPending({ approve: true, kid: requestKid, approvalId: requestId })}>
            Approve revocation
          </button>{" "}
          <button
            type="button"
            disabled={requestKid === "" || requestId === ""}
            onClick={() => {
              void change(() => client.DELETE("/admin/v1/organizations/{organizationId}/keys/{kid}/revocation-requests/{approvalId}", { params: { path: { organizationId, kid: requestKid, approvalId: requestId } } }), "The request is cancelled.");
            }}
          >
            Cancel request
          </button>
        </fieldset>
      )}
      {pending !== null && "approve" in pending && (
        <ConfirmDialog
          open
          onOpenChange={(open) => {
            if (!open) setPending(null);
          }}
          title={`Approve the revocation of ${pending.kid}?`}
          body="Tokens signed with this key stop being accepted at once, yours included: you will sign in again. The reason and the sign-out option are those of the request."
          confirmationText={pending.kid}
          confirmLabel="Approve"
          onConfirm={() => {
            const { kid, approvalId } = pending;
            void change(() => client.POST("/admin/v1/organizations/{organizationId}/keys/{kid}:revoke", { params: { path: { organizationId, kid } }, body: { reason: "approval", approvalId, signOutEveryone: false } }), "The key is revoked.");
          }}
        />
      )}
      {pending !== null && !("approve" in pending) && (
        <ConfirmDialog
          open
          onOpenChange={(open) => {
            if (!open) setPending(null);
          }}
          title={pending.rotate ? "Rotate the signing key?" : platform ? `Ask to revoke ${pending.kid}?` : `Revoke ${pending.kid}?`}
          body={pending.rotate ? "A new key signs from now on. The earlier one is still accepted for a while." : platform ? "Emergency only. This opens a request; nothing is revoked until a different platform owner approves it." : "Emergency only: tokens signed with this key stop being accepted at once."}
          confirmationText={pending.rotate ? "rotate" : pending.kid}
          confirmLabel={pending.rotate ? "Rotate" : "Revoke"}
          {...(pending.rotate ? {} : { extraField: { label: "Reason", value: reason, onValueChange: setReason, required: true } })}
          {...(pending.rotate || !canSignOutAll ? {} : { option: { label: "Also sign everyone out of this organization", checked: signOutEveryone, onCheckedChange: setSignOutEveryone } })}
          onConfirm={() => {
            if (pending.rotate) {
              void change(() => client.POST("/admin/v1/organizations/{organizationId}/keys:rotate", { params: { path: { organizationId } }, body: { purpose: "signing" } }), "A new signing key is active.");
            } else {
              const { kid } = pending;
              void change(() => client.POST("/admin/v1/organizations/{organizationId}/keys/{kid}:revoke", { params: { path: { organizationId, kid } }, body: { reason, signOutEveryone: canSignOutAll && signOutEveryone } }), (status, data) => status === 202 ? opened(data) : `Key ${kid} revoked.`);
            }
          }}
        />
      )}
    </section>
  );
}
