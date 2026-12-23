// The keys of another organization, for a platform owner holding `key.read_tenant` (FR-KEY-004, AS-KEY-21): metadata only, and a revoke button that uses the platform owner's tenant revoke (`key.revoke_tenant`,
// step-up, a reason). Every listing is audited by the server. No key material and no revocation reason ever reach the browser.
import { createAdminKeysClient, type CsrfProvider } from "@synvro/shared/api";
import { parseProblem } from "@synvro/shared/problem-details";
import { retryOnceOnCsrfInvalid, runWithStepUp, type OperationResult } from "@synvro/shared/step-up";
import { useCallback, useEffect, useMemo, useState, type ReactNode } from "react";
import { rewriteToBff } from "../../lib/adminClient.js";
import { ConfirmDialog } from "../../ui/ConfirmDialog.js";

export interface TenantKeysProps {
  organizationId: string;
  organizationName: string;
  getCsrfToken: CsrfProvider;
  /** Holds key.revoke_tenant: shows the revoke button. */
  canRevoke: boolean;
  reauthenticate?: () => Promise<void>;
  refreshSession?: () => Promise<void>;
}

interface TenantKey {
  kid: string;
  purpose: string;
  algorithm: string;
  state: string;
  createdAt: string;
  activateAt?: string | null;
  retireAt?: string | null;
  revokedAt?: string | null;
}

async function signInAgain(): Promise<void> {
  window.location.assign(`/bff/login?returnTo=${encodeURIComponent(window.location.pathname)}&reauthenticate=true`);
}

const day = (value?: string | null): string => value?.slice(0, 10) ?? "";

export function TenantKeys({ organizationId, organizationName, getCsrfToken, canRevoke, reauthenticate = signInAgain, refreshSession = async () => undefined }: TenantKeysProps): ReactNode {
  const client = useMemo(
    () => createAdminKeysClient({ getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff((input, init) => globalThis.fetch(input, init)) }),
    [getCsrfToken],
  );
  const [keys, setKeys] = useState<TenantKey[] | null>(null);
  const [failure, setFailure] = useState<{ title: string; correlationId?: string } | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [revoking, setRevoking] = useState<string | null>(null);
  const [reason, setReason] = useState("");

  const fail = (error: unknown, status: number): void => {
    const p = parseProblem(error, status);
    setFailure({ title: p.title, ...(p.correlationId !== undefined ? { correlationId: p.correlationId } : {}) });
  };

  const load = useCallback(async (): Promise<void> => {
    try {
      const { data, error, response } = await client.GET("/admin/v1/platform/organizations/{organizationId}/keys", { params: { path: { organizationId } } });
      if (data === undefined) {
        fail(error, response.status);
        return;
      }
      setKeys(data.items);
    } catch {
      fail(null, 0);
    }
  }, [client, organizationId]);

  useEffect(() => {
    void load();
  }, [load]);

  async function revoke(kid: string): Promise<void> {
    setFailure(null);
    setNotice(null);
    try {
      const operation = async (): Promise<OperationResult<null>> => {
        const { error, response } = await client.POST("/admin/v1/organizations/{organizationId}/keys/{kid}:revoke", { params: { path: { organizationId, kid } }, body: { reason, signOutEveryone: false } });
        return response.ok ? { ok: true, value: null } : { ok: false, response, error };
      };
      const result = await runWithStepUp(() => retryOnceOnCsrfInvalid(operation, refreshSession), reauthenticate);
      if (!result.ok) {
        fail(result.error, result.response.status);
        return;
      }
      setNotice(`Key ${kid} revoked.`);
      await load();
    } catch {
      fail(null, 0);
    }
  }

  return (
    <section aria-label={`Keys of ${organizationName}`}>
      <h3>Keys of {organizationName}</h3>
      <p>Metadata only. This view is recorded in the audit trail of the platform and of {organizationName}.</p>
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
      {keys !== null && (
        <table>
          <caption>Key versions of {organizationName}</caption>
          <thead>
            <tr>
              <th scope="col">Key</th>
              <th scope="col">Purpose</th>
              <th scope="col">Algorithm</th>
              <th scope="col">State</th>
              <th scope="col">Created</th>
              <th scope="col">Revoked</th>
              <th scope="col">Actions</th>
            </tr>
          </thead>
          <tbody>
            {keys.map((k) => (
              <tr key={k.kid}>
                <td>
                  <code>{k.kid}</code>
                </td>
                <td>{k.purpose}</td>
                <td>{k.algorithm}</td>
                <td>{k.state}</td>
                <td>{day(k.createdAt)}</td>
                <td>{day(k.revokedAt)}</td>
                <td>
                  {canRevoke && (k.state === "Active" || k.state === "Retiring") && (
                    <button
                      type="button"
                      aria-label={`Revoke key ${k.kid}`}
                      onClick={() => {
                        setReason("");
                        setRevoking(k.kid);
                      }}
                    >
                      Revoke…
                    </button>
                  )}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
      {revoking !== null && (
        <ConfirmDialog
          open
          onOpenChange={(open) => {
            if (!open) setRevoking(null);
          }}
          title={`Revoke key ${revoking} of ${organizationName}?`}
          body="The key stops being used at once and a new one takes over. What it signed stops being accepted. It is recorded in both audit trails."
          confirmationText={revoking}
          confirmLabel="Revoke key"
          extraField={{ label: "Reason", value: reason, onValueChange: setReason, required: true }}
          onConfirm={() => {
            void revoke(revoking);
          }}
        />
      )}
    </section>
  );
}
