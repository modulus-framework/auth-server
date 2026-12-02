// FR-ACC-001 / FR-MFA-001, FR-MFA-003, FR-MFA-004: the person's own authenticator through the account API (/account/v1/mfa via the BFF).
// The key and the recovery codes are shown once, when they are made, and are dropped from memory when the person has seen them.
import { parseProblem, type Problem } from "@synvro/shared/problem-details";
import { createTranslator, getCatalog } from "@synvro/shared/i18n";
import { useCallback, useEffect, useMemo, useState, type FormEvent, type ReactNode } from "react";
import { createAccountMfaApi } from "./accountClient.js";
import { messageKeyFor } from "./PasswordScreen.js";
import { redirectToLogin } from "./session.js";

const t = createTranslator(getCatalog("en"));

interface Status {
  totpEnabled: boolean;
  recoveryCodesRemaining: number;
  secondStepPassed: boolean;
}

type Step = { kind: "idle" } | { kind: "enrolling"; secret: string; secretUri: string } | { kind: "codes"; codes: string[] };

export function MfaScreen({ getCsrfToken }: { getCsrfToken: () => string | null }): ReactNode {
  const api = useMemo(() => createAccountMfaApi(getCsrfToken), [getCsrfToken]);
  const [status, setStatus] = useState<Status | null>(null);
  const [step, setStep] = useState<Step>({ kind: "idle" });
  const [code, setCode] = useState("");
  const [failure, setFailure] = useState<Problem | null>(null);
  const [removed, setRemoved] = useState(false);
  const [busy, setBusy] = useState(false);

  /** False when the call did not succeed: the person was sent to sign in again, or the failure is shown. */
  const handle = useCallback((response: Response, error: unknown): boolean => {
    if (response.ok) return true;
    const problem = parseProblem(error, response.status, response.headers.get("retry-after") ?? undefined);
    if (problem.code === "auth.unauthenticated") {
      redirectToLogin();
    } else {
      setFailure(problem);
    }
    return false;
  }, []);

  const load = useCallback(async (): Promise<void> => {
    try {
      const { data, error, response } = await api.GET("/account/v1/mfa", {});
      if (handle(response, error)) setStatus(data as Status);
    } catch {
      setFailure(parseProblem(null));
    }
  }, [api, handle]);

  useEffect(() => {
    void load();
  }, [load]);

  async function run(action: () => Promise<void>): Promise<void> {
    setBusy(true);
    setFailure(null);
    setRemoved(false);
    try {
      await action();
    } catch {
      setFailure(parseProblem(null));
    } finally {
      setBusy(false);
    }
  }

  const begin = (): Promise<void> =>
    run(async () => {
      const { data, error, response } = await api.POST("/account/v1/mfa/totp:begin", {});
      if (handle(response, error)) setStep({ kind: "enrolling", secret: data!.secret, secretUri: data!.secretUri });
    });

  const activate = (event: FormEvent): Promise<void> => {
    event.preventDefault();
    return run(async () => {
      const { data, error, response } = await api.POST("/account/v1/mfa/totp:activate", { body: { code: code.trim() } });
      if (handle(response, error)) {
        setCode("");
        setStep({ kind: "codes", codes: data!.codes });
        await load();
      }
    });
  };

  const regenerate = (): Promise<void> =>
    run(async () => {
      const { data, error, response } = await api.POST("/account/v1/mfa/recovery-codes:regenerate", {});
      if (handle(response, error)) {
        setStep({ kind: "codes", codes: data!.codes });
        await load();
      }
    });

  const remove = (event: FormEvent): Promise<void> => {
    event.preventDefault();
    return run(async () => {
      const { error, response } = await api.DELETE("/account/v1/mfa/totp", { body: { code: code.trim() } });
      if (handle(response, error)) {
        setCode("");
        setRemoved(true);
        await load();
      }
    });
  };

  const needsSecondStep = failure?.originalCode === "account.second_step_required";

  return (
    <section aria-labelledby="mfa-heading">
      <h2 id="mfa-heading">{t("mfa.heading")}</h2>
      <p>{t("mfa.intro")}</p>
      {status === null && failure === null && <p>{t("mfa.loading")}</p>}

      {step.kind === "codes" && (
        <div>
          <h3>{t("mfa.codesHeading")}</h3>
          <p>{t("mfa.codesHelp")}</p>
          <ul>
            {step.codes.map((c) => (
              <li key={c}>
                <code>{c}</code>
              </li>
            ))}
          </ul>
          <button type="button" onClick={() => setStep({ kind: "idle" })}>
            {t("mfa.codesSaved")}
          </button>
        </div>
      )}

      {step.kind === "enrolling" && (
        <form onSubmit={(e) => void activate(e)}>
          <p>{t("mfa.keyHelp")}</p>
          <p>
            {t("mfa.key")}: <code>{step.secret}</code>
          </p>
          <p>
            <a href={step.secretUri}>{t("mfa.open")}</a>
          </p>
          <label>
            {t("mfa.code")}
            <input value={code} onChange={(e) => setCode(e.target.value)} inputMode="numeric" autoComplete="one-time-code" maxLength={32} required />
          </label>
          <button type="submit" disabled={busy}>
            {t("mfa.activate")}
          </button>
        </form>
      )}

      {status !== null && step.kind === "idle" && !status.totpEnabled && (
        <div>
          <p>{t("mfa.off")}</p>
          <button type="button" disabled={busy} onClick={() => void begin()}>
            {t("mfa.setUp")}
          </button>
        </div>
      )}

      {status !== null && step.kind === "idle" && status.totpEnabled && (
        <div>
          <p>{t("mfa.on")}</p>
          <p>
            {t("mfa.codesLeft")}: {status.recoveryCodesRemaining}
          </p>
          {!status.secondStepPassed ? (
            <button type="button" onClick={() => redirectToLogin(true)}>
              {t("mfa.reauthenticate")}
            </button>
          ) : (
            <>
              <p>{t("mfa.newCodesHelp")}</p>
              <button type="button" disabled={busy} onClick={() => void regenerate()}>
                {t("mfa.newCodes")}
              </button>
              <form onSubmit={(e) => void remove(e)}>
                <p>{t("mfa.removeHelp")}</p>
                <label>
                  {t("mfa.code")}
                  <input value={code} onChange={(e) => setCode(e.target.value)} autoComplete="one-time-code" maxLength={32} required />
                </label>
                <button type="submit" disabled={busy}>
                  {t("mfa.remove")}
                </button>
              </form>
            </>
          )}
        </div>
      )}

      <div aria-live="polite">
        {removed && <p role="status">{t("mfa.removed")}</p>}
        {failure !== null && (
          <div role="alert">
            <p>{t(messageKeyFor(failure))}</p>
            {needsSecondStep && (
              <button type="button" onClick={() => redirectToLogin(true)}>
                {t("mfa.reauthenticate")}
              </button>
            )}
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
