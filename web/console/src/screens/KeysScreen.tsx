// Signing keys (FR-CON-004, spec 006): metadata only, rotation and emergency revocation. No key material ever reaches the browser.
import { createAdminKeysClient, type AdminKeysPaths, type CsrfProvider } from "@synvro/shared/api";
import { parseProblem } from "@synvro/shared/problem-details";
import { retryOnceOnCsrfInvalid, runWithStepUp, type OperationResult } from "@synvro/shared/step-up";
import { useCallback, useEffect, useMemo, useState, type ReactNode } from "react";
import { rewriteToBff } from "../adminClient.js";
import { ConfirmDialog } from "../components/ConfirmDialog.js";

type Key = AdminKeysPaths["/admin/v1/organizations/{organizationId}/keys"]["get"]["responses"]["200"]["content"]["application/json"]["items"][number];

export interface KeysScreenProps {
  organizationId: string;
  getCsrfToken: CsrfProvider;
  canRotate: boolean;
  canRevoke: boolean;
  /** Holds session.revoke_all: may sign everyone out when revoking a key (FR-KEY-004). */
  canSignOutAll?: boolean;
  reauthenticate?: () => Promise<void>;
  refreshSession?: () => Promise<void>;
}

async function signInAgain(): Promise<void> {
  window.location.assign(`/bff/login?returnTo=${encodeURIComponent(window.location.pathname)}&reauthenticate=true`);
}

const day = (value?: string | null): string => value?.slice(0, 10) ?? "";

export function KeysScreen({ organizationId, getCsrfToken, canRotate, canRevoke, canSignOutAll = false, reauthenticate = signInAgain, refreshSession = async () => undefined }: KeysScreenProps): ReactNode {
  const client = useMemo(
    () => createAdminKeysClient({ getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff((input, init) => globalThis.fetch(input, init)) }),
    [getCsrfToken],
  );
  const [keys, setKeys] = useState<Key[] | null>(null);
  const [failure, setFailure] = useState<{ title: string; correlationId?: string } | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [pending, setPending] = useState<{ rotate: true } | { rotate: false; kid: string } | null>(null);
  const [reason, setReason] = useState("");
  const [signOutEveryone, setSignOutEveryone] = useState(false);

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

  useEffect(() => {
    void load();
  }, [load]);

  async function change(call: () => Promise<{ error?: unknown; response: Response }>, done: string): Promise<void> {
    setFailure(null);
    setNotice(null);
    try {
      const operation = async (): Promise<OperationResult<true>> => {
        const { error, response } = await call();
        return response.ok ? { ok: true, value: true } : { ok: false, response, error };
      };
      const result = await runWithStepUp(() => retryOnceOnCsrfInvalid(operation, refreshSession), reauthenticate);
      if (!result.ok) {
        fail(result.error, result.response.status);
        return;
      }
      setNotice(done);
      await load();
    } catch {
      fail(null, 0);
    }
  }

  return (
    <section aria-labelledby="keys-heading">
      <h2 id="keys-heading">Signing keys</h2>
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
      {keys !== null && canRotate && (
        <p>
          <button type="button" onClick={() => setPending({ rotate: true })}>
            Rotate signing key
          </button>
        </p>
      )}
      {keys !== null && (
        <div className="table-scroll" tabIndex={0} role="region" aria-label="Keys">
          <table>
            <caption>Keys of this organization</caption>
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
                  <td>{k.state}</td>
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
      {pending !== null && (
        <ConfirmDialog
          open
          onOpenChange={(open) => {
            if (!open) setPending(null);
          }}
          title={pending.rotate ? "Rotate the signing key?" : `Revoke ${pending.kid}?`}
          body={pending.rotate ? "A new key signs from now on. The earlier one is still accepted for a while." : "Emergency only: tokens signed with this key stop being accepted at once."}
          confirmationText={pending.rotate ? "rotate" : pending.kid}
          confirmLabel={pending.rotate ? "Rotate" : "Revoke"}
          {...(pending.rotate ? {} : { extraField: { label: "Reason", value: reason, onValueChange: setReason, required: true } })}
          {...(pending.rotate || !canSignOutAll ? {} : { option: { label: "Also sign everyone out of this organization", checked: signOutEveryone, onCheckedChange: setSignOutEveryone } })}
          onConfirm={() => {
            if (pending.rotate) {
              void change(() => client.POST("/admin/v1/organizations/{organizationId}/keys:rotate", { params: { path: { organizationId } }, body: { purpose: "signing" } }), "A new signing key is active.");
            } else {
              const { kid } = pending;
              void change(() => client.POST("/admin/v1/organizations/{organizationId}/keys/{kid}:revoke", { params: { path: { organizationId, kid } }, body: { reason, signOutEveryone: canSignOutAll && signOutEveryone } }), `Key ${kid} revoked.`);
            }
          }}
        />
      )}
    </section>
  );
}
