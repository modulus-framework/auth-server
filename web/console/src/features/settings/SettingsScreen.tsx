// Organization settings (FR-CON-004, AS-CON-11). Only settings the product enforces are offered. The API replaces the whole document, so the document that was read is
// sent back with just the changed values, under the ETag that came with it. A concurrent edit opens a dialog: merge or discard (FR-CON-005, AS-CON-06).
import * as Dialog from "@radix-ui/react-dialog";
import type { CsrfProvider } from "@synvro/shared/api";
import { parseProblem, type Problem } from "@synvro/shared/problem-details";
import { retryOnceOnCsrfInvalid } from "@synvro/shared/step-up";
import { useCallback, useEffect, useRef, useState, type FormEvent, type ReactNode } from "react";
import { createProxiedAdminOrganizationsClient } from "../../lib/adminClient.js";

/** The parts of the settings document this screen reads. Everything else is carried through untouched. */
interface SettingsDocument {
  password: Record<string, unknown>;
  mfa: Record<string, unknown>;
  session: Record<string, unknown>;
  registration: Record<string, unknown>;
  tokens?: Record<string, unknown>;
  [key: string]: unknown;
}

interface Loaded {
  document: SettingsDocument;
  etag: string;
}

interface Values {
  passwordMinLength: string;
  passwordHistory: string;
  /** Empty: passwords do not expire. */
  passwordExpiry: string;
  mfaRequired: boolean;
  sessionMinutes: string;
  /** Empty: the platform's default idle timeout applies. */
  idleMinutes: string;
  /** Empty: no limit of sessions per person. */
  maxSessions: string;
  sessionStrategy: "evict-oldest" | "block";
  selfRegistration: boolean;
  requireApproval: boolean;
  invitationDays: string;
  /** Empty: the platform's token lifetime applies. */
  accessMinutes: string;
  idTokenMinutes: string;
  refreshMinutes: string;
}

/** The server's default when no lifetime was ever stored. */
const DEFAULT_INVITATION_DAYS = 7;

/** The security baseline's floor, and the longest minimum the API accepts. The platform may require more; the server says so when saving. */
const PASSWORD_MIN = 12;
const PASSWORD_MAX = 128;

/** How many recent passwords, the current one included, cannot be chosen again: the platform's floor, also in effect when nothing is stored, and the most an organization may ask for. */
const HISTORY_MIN = 5;
const HISTORY_MAX = 24;

/** The fewest and most days after which a password may be made to expire. */
const EXPIRY_MIN = 30;
const EXPIRY_MAX = 365;

/** The server's default when no session lifetime was ever stored, and the platform's default ceiling (30 days). A lower ceiling is reported by the server when saving. */
const DEFAULT_SESSION_MINUTES = 720;
const SESSION_MAX_MINUTES = 43200;
const SESSION_MIN_MINUTES = 5;
/** The idle timeout has the same bounds as the lifetime; a person may hold 1 to 100 sessions. */
const SESSIONS_MAX = 100;

/** Token lifetimes can only be made shorter than the platform's: 10 minutes for access and ID tokens, 30 days for refresh tokens. */
const TOKEN_MIN_MINUTES = 1;
const TOKEN_MAX_MINUTES = 10;
const REFRESH_MIN_MINUTES = 60;
const REFRESH_MAX_MINUTES = 43200;

function valuesOf(document: SettingsDocument): Values {
  return {
    passwordMinLength: String(document.password["minLength"] ?? PASSWORD_MIN),
    passwordHistory: String(document.password["historyCount"] ?? HISTORY_MIN),
    passwordExpiry: String(document.password["expiryDays"] ?? ""),
    mfaRequired: document.mfa["required"] === true,
    sessionMinutes: String(document.session["absoluteLifetimeMinutes"] ?? DEFAULT_SESSION_MINUTES),
    idleMinutes: String(document.session["idleTimeoutMinutes"] ?? ""),
    maxSessions: String(document.session["maxConcurrentSessions"] ?? ""),
    sessionStrategy: document.session["concurrentSessionStrategy"] === "block" ? "block" : "evict-oldest",
    selfRegistration: document.registration["selfRegistration"] === true,
    requireApproval: document.registration["requireApproval"] === true,
    invitationDays: String(document.registration["invitationLifetimeDays"] ?? DEFAULT_INVITATION_DAYS),
    accessMinutes: String(document.tokens?.["accessTokenMinutes"] ?? ""),
    idTokenMinutes: String(document.tokens?.["idTokenMinutes"] ?? ""),
    refreshMinutes: String(document.tokens?.["refreshTokenMinutes"] ?? ""),
  };
}

function changedFields(before: Values, after: Values): Partial<Values> {
  return Object.fromEntries(Object.entries(after).filter(([key, value]) => before[key as keyof Values] !== value)) as Partial<Values>;
}

/** Switching expiry off removes the setting: the API takes a number of days or nothing. */
function withExpiry(password: Record<string, unknown>, chosen: string | undefined): Record<string, unknown> {
  if (chosen === undefined) return password;
  const { expiryDays: _, ...rest } = password;
  return chosen === "" ? rest : { ...rest, expiryDays: Number(chosen) };
}

/** The session section: the lifetime, and the two optional settings, which are removed when emptied (the API takes a number or nothing, and a strategy only with a limit). */
function withSession(session: Record<string, unknown>, changes: Partial<Values>, values: Values): Record<string, unknown> {
  const { idleTimeoutMinutes: _idle, maxConcurrentSessions: _max, concurrentSessionStrategy: _strategy, ...rest } = session;
  const kept: Record<string, unknown> = { ...rest };
  if (changes.sessionMinutes !== undefined) kept["absoluteLifetimeMinutes"] = Number(changes.sessionMinutes);
  const idle = changes.idleMinutes !== undefined ? changes.idleMinutes : _idle === undefined ? "" : String(_idle);
  if (idle !== "") kept["idleTimeoutMinutes"] = Number(idle);
  const limitTouched = changes.maxSessions !== undefined || changes.sessionStrategy !== undefined;
  if (limitTouched) {
    if (values.maxSessions !== "") {
      kept["maxConcurrentSessions"] = Number(values.maxSessions);
      kept["concurrentSessionStrategy"] = values.sessionStrategy;
    }
  } else {
    if (_max !== undefined) kept["maxConcurrentSessions"] = _max;
    if (_strategy !== undefined) kept["concurrentSessionStrategy"] = _strategy;
  }
  return kept;
}

/** An emptied lifetime is removed, and the section with it when nothing is left. */
function withTokens(document: SettingsDocument, changes: Partial<Values>): SettingsDocument {
  const names = { accessMinutes: "accessTokenMinutes", idTokenMinutes: "idTokenMinutes", refreshMinutes: "refreshTokenMinutes" } as const;
  const touched = (Object.keys(names) as (keyof typeof names)[]).filter((key) => changes[key] !== undefined);
  if (touched.length === 0) return document;
  const kept: Record<string, unknown> = { ...document.tokens };
  for (const key of touched) {
    if (changes[key] === "") delete kept[names[key]];
    else kept[names[key]] = Number(changes[key]);
  }
  const { tokens: _, ...rest } = document;
  return (Object.keys(kept).length === 0 ? rest : { ...rest, tokens: kept }) as SettingsDocument;
}

function withChanges(document: SettingsDocument, changes: Partial<Values>, values: Values): SettingsDocument {
  return {
    ...withTokens(document, changes),
    password: withExpiry(
      {
        ...document.password,
        ...(changes.passwordMinLength !== undefined ? { minLength: Number(changes.passwordMinLength) } : {}),
        ...(changes.passwordHistory !== undefined ? { historyCount: Number(changes.passwordHistory) } : {}),
      },
      changes.passwordExpiry,
    ),
    mfa: { ...document.mfa, ...(changes.mfaRequired !== undefined ? { required: changes.mfaRequired } : {}) },
    session: withSession(document.session, changes, values),
    registration: {
      ...document.registration,
      ...(changes.selfRegistration !== undefined ? { selfRegistration: changes.selfRegistration } : {}),
      ...(changes.requireApproval !== undefined ? { requireApproval: changes.requireApproval } : {}),
      ...(changes.invitationDays !== undefined ? { invitationLifetimeDays: Number(changes.invitationDays) } : {}),
    },
  };
}

function problemOf(error: unknown, response: Response): Problem {
  return parseProblem(error ?? null, response.status, response.headers.get("retry-after") ?? undefined);
}

function isStale(problem: Problem): boolean {
  return problem.originalCode === "settings.stale_version" || problem.code === "concurrency.stale";
}

export interface SettingsScreenProps {
  organizationId: string;
  /** Whether the caller holds organization.settings.update; the server remains the authority. */
  canUpdate: boolean;
  /** The Platform Organization never allows self-registration. */
  isPlatform: boolean;
  getCsrfToken: CsrfProvider;
  /** Re-fetch the session (new CSRF token) after csrf.invalid. */
  refreshSession?: () => Promise<void>;
}

export function SettingsScreen({ organizationId, canUpdate, isPlatform, getCsrfToken, refreshSession = async () => undefined }: SettingsScreenProps): ReactNode {
  const [loaded, setLoaded] = useState<Loaded | null>(null);
  const [values, setValues] = useState<Values | null>(null);
  const [loadProblem, setLoadProblem] = useState<Problem | null>(null);
  const [saveProblem, setSaveProblem] = useState<Problem | null>(null);
  const [conflict, setConflict] = useState<Problem | null>(null);
  const [saved, setSaved] = useState(false);
  const [busy, setBusy] = useState(false);

  // The session hands out a new token function on every render; the client must not change with it, or the form would be loaded again.
  const csrf = useRef(getCsrfToken);
  csrf.current = getCsrfToken;
  const [client] = useState(() => createProxiedAdminOrganizationsClient({ getCsrfToken: () => csrf.current() }));

  const read = useCallback(async (): Promise<Loaded | null> => {
    const res = await client.GET("/admin/v1/organizations/{organizationId}/settings", { params: { path: { organizationId } } });
    if (res.error !== undefined) {
      setLoadProblem(problemOf(res.error, res.response));
      return null;
    }
    return { document: res.data as unknown as SettingsDocument, etag: res.response.headers.get("etag") ?? "" };
  }, [client, organizationId]);

  useEffect(() => {
    let cancelled = false;
    void read().then((result) => {
      if (cancelled || result === null) return;
      setLoaded(result);
      setValues(valuesOf(result.document));
    });
    return () => {
      cancelled = true;
    };
  }, [read]);

  // As ConfirmDialog does: the page behind the open dialog leaves the focus order too.
  useEffect(() => {
    const page = conflict !== null ? document.getElementById("root") : null;
    page?.setAttribute("inert", "");
    return () => page?.removeAttribute("inert");
  }, [conflict]);

  if (loadProblem !== null) {
    return <ProblemAlert problem={loadProblem} />;
  }

  if (loaded === null || values === null) {
    return <p aria-busy="true">Loading…</p>;
  }

  const changes = changedFields(valuesOf(loaded.document), values);
  const daysValid = /^[1-7]$/.test(values.invitationDays);
  const passwordValid = /^\d{1,3}$/.test(values.passwordMinLength) && Number(values.passwordMinLength) >= PASSWORD_MIN && Number(values.passwordMinLength) <= PASSWORD_MAX;
  const historyValid = /^\d{1,2}$/.test(values.passwordHistory) && Number(values.passwordHistory) >= HISTORY_MIN && Number(values.passwordHistory) <= HISTORY_MAX;
  const sessionValid = /^\d{1,5}$/.test(values.sessionMinutes) && Number(values.sessionMinutes) >= SESSION_MIN_MINUTES && Number(values.sessionMinutes) <= SESSION_MAX_MINUTES;
  const idleValid = values.idleMinutes === "" || (/^\d{1,5}$/.test(values.idleMinutes) && Number(values.idleMinutes) >= SESSION_MIN_MINUTES && Number(values.idleMinutes) <= SESSION_MAX_MINUTES);
  const maxSessionsValid = values.maxSessions === "" || (/^\d{1,3}$/.test(values.maxSessions) && Number(values.maxSessions) >= 1 && Number(values.maxSessions) <= SESSIONS_MAX);
  const expiryValid = values.passwordExpiry === "" || (/^\d{2,3}$/.test(values.passwordExpiry) && Number(values.passwordExpiry) >= EXPIRY_MIN && Number(values.passwordExpiry) <= EXPIRY_MAX);
  const lifetimeValid = (value: string, min: number, max: number) => value === "" || (/^\d{1,5}$/.test(value) && Number(value) >= min && Number(value) <= max);
  const accessValid = lifetimeValid(values.accessMinutes, TOKEN_MIN_MINUTES, TOKEN_MAX_MINUTES);
  const idTokenValid = lifetimeValid(values.idTokenMinutes, TOKEN_MIN_MINUTES, TOKEN_MAX_MINUTES);
  const refreshValid = lifetimeValid(values.refreshMinutes, REFRESH_MIN_MINUTES, REFRESH_MAX_MINUTES);
  const valid = accessValid && idTokenValid && refreshValid && daysValid && passwordValid && historyValid && expiryValid && sessionValid && idleValid && maxSessionsValid;
  const edit = (change: Partial<Values>) => {
    setSaved(false);
    setValues({ ...values, ...change });
  };

  const save = async (event: FormEvent) => {
    event.preventDefault();
    if (busy || !valid || Object.keys(changes).length === 0) return;
    setBusy(true);
    setSaved(false);
    setSaveProblem(null);
    try {
      const result = await retryOnceOnCsrfInvalid<Loaded>(async () => {
        const res = await client.PUT("/admin/v1/organizations/{organizationId}/settings", {
          params: { path: { organizationId }, header: { "If-Match": loaded.etag } },
          body: withChanges(loaded.document, changes, values),
        } as unknown as Parameters<typeof client.PUT>[1]);
        return res.error === undefined
          ? { ok: true, value: { document: res.data as unknown as SettingsDocument, etag: res.response.headers.get("etag") ?? "" } }
          : { ok: false, response: res.response, error: res.error };
      }, refreshSession);
      if (result.ok) {
        setLoaded(result.value);
        setValues(valuesOf(result.value.document));
        setSaved(true);
        return;
      }
      const problem = problemOf(result.error, result.response);
      if (isStale(problem)) {
        setConflict(problem);
      } else {
        setSaveProblem(problem);
      }
    } finally {
      setBusy(false);
    }
  };

  // Either way the newer settings are loaded; merging puts this person's own changes back on top, to be reviewed and saved.
  const resolveConflict = async (keepMine: boolean) => {
    const latest = await read();
    setConflict(null);
    if (latest === null) return;
    setLoaded(latest);
    setValues({ ...valuesOf(latest.document), ...(keepMine ? changes : {}) });
  };

  return (
    <section aria-labelledby="settings-heading" className="settings">
      <h3 id="settings-heading">Organization settings</h3>
      {!canUpdate && <p>You can view these settings but not change them.</p>}
      <form onSubmit={(e) => void save(e)} noValidate>
        <fieldset disabled={!canUpdate}>
          <legend>Sign-in</legend>
          <Toggle
            id="mfa-required"
            label="Require two-step verification for everyone"
            help="People without it set it up the next time they sign in. Administrators always need it, whatever is chosen here."
            checked={values.mfaRequired}
            disabled={!canUpdate}
            onChange={(mfaRequired) => edit({ mfaRequired })}
          />
          <NumberField
            id="password-length"
            label="Minimum password length"
            min={PASSWORD_MIN}
            max={PASSWORD_MAX}
            value={values.passwordMinLength}
            valid={passwordValid}
            help={passwordValid ? "From 12 to 128. Applies when a password is set or changed; existing passwords keep working." : "Enter a whole number from 12 to 128."}
            disabled={!canUpdate}
            onChange={(passwordMinLength) => edit({ passwordMinLength })}
          />
          <NumberField
            id="password-history"
            label="Passwords that cannot be reused"
            min={HISTORY_MIN}
            max={HISTORY_MAX}
            value={values.passwordHistory}
            valid={historyValid}
            help={historyValid ? "From 5 to 24: how many of a person's latest passwords, the current one included, they cannot choose again. After the number is raised, the longer history builds up from the next password change." : `Enter a whole number from ${HISTORY_MIN} to ${HISTORY_MAX}.`}
            disabled={!canUpdate}
            onChange={(passwordHistory) => edit({ passwordHistory })}
          />
          {!isPlatform && (
            <NumberField
              id="password-expiry"
              label="Password expiry (days)"
              min={EXPIRY_MIN}
              max={EXPIRY_MAX}
              value={values.passwordExpiry}
              valid={expiryValid}
              help={
                expiryValid
                  ? "Empty: passwords do not expire. From 30 to 365: a password older than this is replaced at the person's next sign-in, existing passwords included. Open sessions are not ended."
                  : "Enter a whole number from 30 to 365, or leave it empty."
              }
              disabled={!canUpdate}
              onChange={(passwordExpiry) => edit({ passwordExpiry })}
            />
          )}
          <NumberField
            id="session-lifetime"
            label="Sign-in session lifetime (minutes)"
            min={SESSION_MIN_MINUTES}
            max={SESSION_MAX_MINUTES}
            value={values.sessionMinutes}
            valid={sessionValid}
            help={
              sessionValid
                ? "Counted from sign-in, however active the person is; applications' refresh tokens end then too. A shorter time also ends sessions already open, yours included. A longer one applies from the next sign-in."
                : `Enter a whole number from ${SESSION_MIN_MINUTES} to ${SESSION_MAX_MINUTES}.`
            }
            disabled={!canUpdate}
            onChange={(sessionMinutes) => edit({ sessionMinutes })}
          />
          <NumberField
            id="session-idle"
            label="Idle timeout (minutes)"
            min={SESSION_MIN_MINUTES}
            max={SESSION_MAX_MINUTES}
            value={values.idleMinutes}
            valid={idleValid}
            help={
              idleValid
                ? "Empty: 60 minutes. A session unused for this long ends. A change applies at once to sessions already open."
                : `Enter a whole number from ${SESSION_MIN_MINUTES} to ${SESSION_MAX_MINUTES}, or leave it empty.`
            }
            disabled={!canUpdate}
            onChange={(idleMinutes) => edit({ idleMinutes })}
          />
          <NumberField
            id="session-limit"
            label="Sessions one person may hold at once"
            min={1}
            max={SESSIONS_MAX}
            value={values.maxSessions}
            valid={maxSessionsValid}
            help={
              maxSessionsValid
                ? "Empty: no limit. Counted per person, over sessions still alive."
                : `Enter a whole number from 1 to ${SESSIONS_MAX}, or leave it empty.`
            }
            disabled={!canUpdate}
            onChange={(maxSessions) => edit({ maxSessions })}
          />
          <p>
            <label htmlFor="session-strategy">At the limit</label>
            <select
              id="session-strategy"
              value={values.sessionStrategy}
              disabled={!canUpdate || values.maxSessions === "" || !maxSessionsValid}
              aria-describedby="session-strategy-help"
              onChange={(e) => edit({ sessionStrategy: e.target.value as Values["sessionStrategy"] })}
            >
              <option value="evict-oldest">End the person's oldest session</option>
              <option value="block">Refuse the new sign-in</option>
            </select>
            <span id="session-strategy-help" className="help">
              Ending the oldest session also revokes the tokens issued under it. Refusing happens after the password and second step.
            </span>
          </p>
        </fieldset>
        <fieldset disabled={!canUpdate}>
          <legend>Token lifetimes</legend>
          {(
            [
              ["access-token", "Access token lifetime (minutes)", "accessMinutes", accessValid, TOKEN_MIN_MINUTES, TOKEN_MAX_MINUTES, "Empty: 10 minutes."],
              ["id-token", "ID token lifetime (minutes)", "idTokenMinutes", idTokenValid, TOKEN_MIN_MINUTES, TOKEN_MAX_MINUTES, "Empty: the platform's lifetime."],
              ["refresh-token", "Refresh token lifetime (minutes)", "refreshMinutes", refreshValid, REFRESH_MIN_MINUTES, REFRESH_MAX_MINUTES, "Empty: 30 days."],
            ] as const
          ).map(([id, label, key, fieldValid, min, max, unset]) => (
            <NumberField
              key={id}
              id={id}
              label={label}
              min={min}
              max={max}
              value={values[key]}
              valid={fieldValid}
              help={fieldValid ? `${unset} From ${min} to ${max}. Applies to tokens issued after the change; an application may set a shorter one.` : `Enter a whole number from ${min} to ${max}, or leave it empty.`}
              disabled={!canUpdate}
              onChange={(value) => edit({ [key]: value })}
            />
          ))}
        </fieldset>
        <fieldset disabled={!canUpdate}>
          <legend>New accounts</legend>
          {!isPlatform && (
            <Toggle
              id="self-registration"
              label="Let visitors create their own account"
              help="Anyone who can reach the sign-in page can register. The account works only after the email address is verified."
              checked={values.selfRegistration}
              disabled={!canUpdate}
              onChange={(selfRegistration) => edit({ selfRegistration })}
            />
          )}
          {!isPlatform && (
            <Toggle
              id="require-approval"
              label="Approve new registrations before they can sign in"
              help="After confirming the address, the person waits until an administrator activates the account in Users."
              checked={values.requireApproval}
              disabled={!canUpdate}
              onChange={(requireApproval) => edit({ requireApproval })}
            />
          )}
          <NumberField
            id="invitation-days"
            label="Days an invitation stays valid"
            min={1}
            max={7}
            value={values.invitationDays}
            valid={daysValid}
            help={daysValid ? "From 1 to 7. Invitations already sent keep their date." : "Enter a whole number from 1 to 7."}
            disabled={!canUpdate}
            onChange={(invitationDays) => edit({ invitationDays })}
          />
        </fieldset>
        {saveProblem !== null && <ProblemAlert problem={saveProblem} />}
        {canUpdate && (
          <p>
            <button type="submit" disabled={busy || !valid || Object.keys(changes).length === 0}>
              Save changes
            </button>
          </p>
        )}
        {saved && <p role="status">Settings saved.</p>}
      </form>
      <Dialog.Root open={conflict !== null}>
        <Dialog.Portal>
          <Dialog.Overlay className="confirm-dialog-overlay" />
          {/* A choice is needed: closing the dialog would leave a form that can no longer be saved. */}
          <Dialog.Content className="confirm-dialog" role="alertdialog" onEscapeKeyDown={(e) => e.preventDefault()} onInteractOutside={(e) => e.preventDefault()}>
            <Dialog.Title>The settings were changed by someone else</Dialog.Title>
            <Dialog.Description>Nothing was saved. Keep your changes to apply them to the newer settings and review them before saving, or discard them.</Dialog.Description>
            {conflict?.correlationId !== undefined && (
              <p>
                Error reference: <code>{conflict.correlationId}</code>
              </p>
            )}
            <div>
              <button type="button" onClick={() => void resolveConflict(false)}>
                Discard my changes
              </button>
              <button type="button" onClick={() => void resolveConflict(true)}>
                Keep my changes
              </button>
            </div>
          </Dialog.Content>
        </Dialog.Portal>
      </Dialog.Root>
    </section>
  );
}

function Toggle({ id, label, help, checked, disabled, onChange }: { id: string; label: string; help: string; checked: boolean; disabled: boolean; onChange: (checked: boolean) => void }): ReactNode {
  return (
    <p className="toggle">
      <input id={id} type="checkbox" checked={checked} disabled={disabled} aria-describedby={`${id}-help`} onChange={(e) => onChange(e.target.checked)} />
      <label htmlFor={id}>{label}</label>
      <span id={`${id}-help`} className="help">
        {help}
      </span>
    </p>
  );
}

function NumberField({ id, label, min, max, value, valid, help, disabled, onChange }: { id: string; label: string; min: number; max: number; value: string; valid: boolean; help: string; disabled: boolean; onChange: (value: string) => void }): ReactNode {
  return (
    <p>
      <label htmlFor={id}>{label}</label>
      <input id={id} type="number" inputMode="numeric" min={min} max={max} step={1} value={value} disabled={disabled} aria-invalid={!valid} aria-describedby={`${id}-help`} onChange={(e) => onChange(e.target.value)} />
      <span id={`${id}-help`} className="help">
        {help}
      </span>
    </p>
  );
}

function ProblemAlert({ problem }: { problem: Problem }): ReactNode {
  return (
    <div role="alert">
      <p>{problem.title}</p>
      {problem.errors.length > 0 && (
        <ul>
          {problem.errors.map((e) => (
            <li key={`${e.field}:${e.code}`}>
              {e.field}: {e.message !== "" ? e.message : e.code}
            </li>
          ))}
        </ul>
      )}
      {problem.correlationId !== undefined && (
        <p>
          Error reference: <code>{problem.correlationId}</code>
        </p>
      )}
    </div>
  );
}
