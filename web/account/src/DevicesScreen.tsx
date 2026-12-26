// FR-ACC-001 / FR-SES-009 / FR-SES-010: the person's own devices (GET, DELETE /account/v1/devices via the BFF). A browser that is itself an approved device can approve
// a waiting one by signing a challenge with its key; the server allows that only where the organization chose it. Registering happens at sign-in, never from here.
import { parseProblem, type Problem } from "@synvro/shared/problem-details";
import { createTranslator, getCatalog } from "@synvro/shared/i18n";
import { useCallback, useEffect, useMemo, useState, type ReactNode } from "react";
import { createAccountSessionsApi } from "./accountClient.js";
import { findThisDevice, signApproval, type ThisDevice } from "./deviceKey.js";
import { messageKeyFor } from "./PasswordScreen.js";
import { redirectToLogin } from "./session.js";

const t = createTranslator(getCatalog("en"));

interface Device {
  id: string;
  label: string;
  state: string;
  keyThumbprint: string;
  requestedAt: string;
  lastProofAt?: string;
}

type Action = "approve" | "remove";
type Notice = { kind: "approved" } | { kind: "removed" } | { kind: "failed"; problem: Problem } | null;

const when = (value: string): string => new Date(value).toLocaleString("en", { dateStyle: "medium", timeStyle: "short" });

export function DevicesScreen({ getCsrfToken }: { getCsrfToken: () => string | null }): ReactNode {
  // The device routes are in the sessions module's contract.
  const api = useMemo(() => createAccountSessionsApi(getCsrfToken), [getCsrfToken]);
  const [devices, setDevices] = useState<Device[] | null>(null);
  const [own, setOwn] = useState<ThisDevice | null>(null);
  const [asking, setAsking] = useState<{ id: string; action: Action } | null>(null);
  const [notice, setNotice] = useState<Notice>(null);
  const [busy, setBusy] = useState(false);

  /** Returns false when the request failed. A failure is shown, never thrown. */
  const handle = useCallback((response: Response, error: unknown): boolean => {
    if (response.ok) return true;
    const problem = parseProblem(error, response.status, response.headers.get("retry-after") ?? undefined);
    if (problem.code === "auth.unauthenticated") {
      redirectToLogin();
      return false;
    }
    setNotice({ kind: "failed", problem });
    return false;
  }, []);

  const load = useCallback(async (): Promise<void> => {
    try {
      const { data, error, response } = await api.GET("/account/v1/devices", {});
      if (!handle(response, error)) return;
      const items = (data?.items ?? []) as Device[];
      setOwn(await findThisDevice(items));
      setDevices(items);
    } catch {
      setNotice({ kind: "failed", problem: parseProblem(null) });
    }
  }, [api, handle]);

  useEffect(() => {
    void load();
  }, [load]);

  async function run(action: () => Promise<boolean>, done: Notice): Promise<void> {
    setBusy(true);
    setNotice(null);
    try {
      if (await action()) setNotice(done);
    } catch {
      setNotice({ kind: "failed", problem: parseProblem(null) });
    } finally {
      // Whatever came of it, show what is true now.
      setAsking(null);
      await load();
      setBusy(false);
    }
  }

  const approve = (target: Device, approver: ThisDevice) =>
    run(async () => {
      const challenge = await api.POST("/account/v1/devices/challenges", { body: { deviceId: target.id, approverDeviceId: approver.deviceId } });
      if (!handle(challenge.response, challenge.error)) return false;
      const signature = await signApproval(approver.key, challenge.data!, target.id);
      const { error, response } = await api.POST("/account/v1/devices/{deviceId}:approve", {
        params: { path: { deviceId: target.id } },
        body: { approverDeviceId: approver.deviceId, challengeId: challenge.data!.challengeId, signature },
      });
      return handle(response, error);
    }, { kind: "approved" });

  const remove = (target: Device) =>
    run(async () => {
      const { error, response } = await api.DELETE("/account/v1/devices/{deviceId}", { params: { path: { deviceId: target.id } } });
      return handle(response, error);
    }, { kind: "removed" });

  const approver = own !== null && devices?.some((d) => d.id === own.deviceId && d.state === "Approved") === true ? own : null;
  const approved = (devices ?? []).filter((d) => d.state === "Approved").length;
  const failure = notice?.kind === "failed" ? notice.problem : null;

  return (
    <section aria-labelledby="devices-heading">
      <h2 id="devices-heading">{t("devices.heading")}</h2>
      <p>{t("devices.intro")}</p>
      {devices === null && failure === null && <p>{t("devices.loading")}</p>}
      {devices !== null && devices.length === 0 && <p>{t("devices.none")}</p>}
      {approver === null && devices?.some((d) => d.state === "Pending") === true && <p>{t("devices.approveElsewhere")}</p>}
      {devices !== null && devices.length > 0 && (
        <ul>
          {devices.map((d) => {
            const mine = own?.deviceId === d.id;
            const live = d.state === "Pending" || d.state === "Approved" || d.state === "Suspended";
            const question = asking?.id === d.id ? asking.action : null;
            const removeLabel = t(d.state === "Pending" ? "devices.withdraw" : "devices.remove");
            return (
              <li key={d.id}>
                <strong>{d.label}</strong> {mine && <em>{t("devices.thisBrowser")}</em>}
                <p>{t(`devices.state.${d.state}`)}</p>
                <p>
                  {t("devices.registeredAt")}: {when(d.requestedAt)}
                </p>
                {d.lastProofAt !== undefined && (
                  <p>
                    {t("devices.lastUsed")}: {when(d.lastProofAt)}
                  </p>
                )}
                {question === null && d.state === "Pending" && !mine && approver !== null && (
                  <button type="button" disabled={busy} aria-label={`${t("devices.approve")}: ${d.label}`} onClick={() => setAsking({ id: d.id, action: "approve" })}>
                    {t("devices.approve")}
                  </button>
                )}
                {question === null && live && (
                  <button type="button" disabled={busy} aria-label={`${removeLabel}: ${d.label}`} onClick={() => setAsking({ id: d.id, action: "remove" })}>
                    {removeLabel}
                  </button>
                )}
                {question !== null && (
                  <div role="group" aria-label={d.label}>
                    {question === "approve" ? (
                      <p>{t("devices.confirmApprove")}</p>
                    ) : (
                      <>
                        <p>{t("devices.confirmRemove")}</p>
                        {d.state === "Approved" && approved === 1 && <p>{t("devices.lastApproved")}</p>}
                        {mine && <p>{t("devices.removingThis")}</p>}
                      </>
                    )}
                    <button type="button" disabled={busy} onClick={() => void (question === "approve" && approver !== null ? approve(d, approver) : remove(d))}>
                      {t(question === "approve" ? "devices.yesApprove" : "devices.yesRemove")}
                    </button>
                    <button type="button" disabled={busy} onClick={() => setAsking(null)}>
                      {t("devices.cancel")}
                    </button>
                  </div>
                )}
              </li>
            );
          })}
        </ul>
      )}
      <div aria-live="polite">
        {notice?.kind === "approved" && <p role="status">{t("devices.approved")}</p>}
        {notice?.kind === "removed" && <p role="status">{t("devices.removed")}</p>}
        {failure !== null && (
          <div role="alert">
            <p>{t(messageKeyFor(failure))}</p>
            {failure.correlationId !== undefined && (
              <p>
                {t("common.error.correlationId")}: <code>{failure.correlationId}</code>
              </p>
            )}
          </div>
        )}
      </div>
    </section>
  );
}
