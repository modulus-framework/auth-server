// Audit log (FR-CON-004, spec 015): the organization's records, newest first, and the integrity check of its chain. The organization id comes from the session.
// A check that no anchor covers is never presented as a confirmation.
import { createAuditClient, type AuditPaths, type CsrfProvider } from "@synvro/shared/api";
import { parseProblem } from "@synvro/shared/problem-details";
import { retryOnceOnCsrfInvalid, type OperationResult } from "@synvro/shared/step-up";
import { useCallback, useEffect, useMemo, useState, type FormEvent, type ReactNode } from "react";
import { rewriteToBff } from "../../lib/adminClient.js";
import { PageHeader } from "../../ui/PageHeader.js";
import { StatusBadge } from "../../ui/StatusBadge.js";
import { Tabs } from "../../ui/Tabs.js";
import { SecurityEvents } from "./SecurityEvents.js";

type Events = AuditPaths["/admin/v1/organizations/{organizationId}/audit-events"]["get"];
type AuditEvent = NonNullable<Events["responses"]["200"]["content"]["application/json"]["items"]>[number];
type Filters = NonNullable<Events["parameters"]["query"]>;
type Verification = AuditPaths["/admin/v1/audit:verify"]["post"]["responses"]["200"]["content"]["application/json"];
type Failure = { title: string; correlationId?: string };

export interface AuditScreenProps {
  organizationId: string;
  getCsrfToken: CsrfProvider;
  canVerify: boolean;
  refreshSession?: () => Promise<void>;
}

const EMPTY = { action: "", outcome: "", actor: "", target: "", correlationId: "", from: "", to: "" };

export function AuditScreen({ organizationId, getCsrfToken, canVerify, refreshSession = async () => undefined }: AuditScreenProps): ReactNode {
  const client = useMemo(
    () => createAuditClient({ getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff((input, init) => globalThis.fetch(input, init)) }),
    [getCsrfToken],
  );
  const [form, setForm] = useState(EMPTY);
  const [filters, setFilters] = useState<Filters>({});
  const [items, setItems] = useState<AuditEvent[] | null>(null);
  const [next, setNext] = useState<string | null>(null);
  const [failure, setFailure] = useState<Failure | null>(null);
  const [verification, setVerification] = useState<Verification | null>(null);
  const [checking, setChecking] = useState(false);

  const fail = (error: unknown, status: number): void => {
    const p = parseProblem(error, status);
    setFailure({ title: p.title, ...(p.correlationId !== undefined ? { correlationId: p.correlationId } : {}) });
  };

  const load = useCallback(
    async (query: Filters, cursor?: string): Promise<void> => {
      setFailure(null);
      try {
        const { data, error, response } = await client.GET("/admin/v1/organizations/{organizationId}/audit-events", {
          params: { path: { organizationId }, query: { ...query, ...(cursor === undefined ? {} : { cursor }) } },
        });
        if (data === undefined) {
          fail(error, response.status);
          return;
        }
        setItems((current) => (cursor === undefined ? (data.items ?? []) : [...(current ?? []), ...(data.items ?? [])]));
        setNext(data.nextCursor ?? null);
      } catch {
        fail(null, 0);
      }
    },
    [client, organizationId],
  );

  useEffect(() => {
    void load(filters);
  }, [load, filters]);

  function search(event: FormEvent): void {
    event.preventDefault();
    const query = Object.fromEntries(Object.entries(form).filter(([, v]) => v !== "")) as Record<string, string>;
    // The inputs give local time; the server wants an offset.
    for (const key of ["from", "to"]) {
      const value = query[key];
      if (value !== undefined) query[key] = new Date(value).toISOString();
    }
    setItems(null);
    setNext(null);
    setFilters(query as Filters);
  }

  async function verify(): Promise<void> {
    setChecking(true);
    setFailure(null);
    setVerification(null);
    try {
      const operation = async (): Promise<OperationResult<Verification>> => {
        const { data, error, response } = await client.POST("/admin/v1/audit:verify", {});
        return data === undefined ? { ok: false, response, error } : { ok: true, value: data };
      };
      const result = await retryOnceOnCsrfInvalid(operation, refreshSession);
      if (result.ok) setVerification(result.value);
      else fail(result.error, result.response.status);
    } catch {
      fail(null, 0);
    } finally {
      setChecking(false);
    }
  }

  const input = (key: keyof typeof EMPTY, label: string, type = "text") => (
    <label>
      {label}
      <input type={type} value={form[key]} onChange={(e) => setForm({ ...form, [key]: e.target.value })} autoComplete="off" />
    </label>
  );

  return (
    <section aria-labelledby="audit-heading">
      <PageHeader
        id="audit-heading"
        title="Audit log"
        description="What was done in this organization, by whom, and whether it succeeded."
        actions={
          canVerify && (
            <button type="button" disabled={checking} onClick={() => void verify()}>
              Check integrity
            </button>
          )
        }
      />
      {verification !== null && verification.verified && (
        <p role="status">
          {verification.eventsChecked} records checked, none altered.{" "}
          {verification.anchorMatch ? "An off-host anchor agrees. Records newer than that anchor are not covered by it." : "No anchor confirms this: none covers these records yet, or the anchors cannot be read."}
        </p>
      )}
      {verification !== null && !verification.verified && (
        <div role="alert">
          <p>
            The audit log does not verify.
            {verification.firstBrokenEventId !== undefined ? ` First broken record: ${verification.firstBrokenEventId}` : " No single record could be named."}
          </p>
        </div>
      )}
      <Tabs
        label="Audit log"
        tabs={[
          {
            id: "records",
            label: "Records",
            content: (
              <>
              <form className="filters" aria-label="Search" onSubmit={search}>
                {input("action", "Action")}
                <label>
                  Outcome
                  <select value={form.outcome} onChange={(e) => setForm({ ...form, outcome: e.target.value })}>
                    <option value="">Any</option>
                    <option value="success">success</option>
                    <option value="failure">failure</option>
                    <option value="denied">denied</option>
                  </select>
                </label>
                {input("actor", "Actor ID")}
                {input("target", "Target ID")}
                {input("correlationId", "Correlation ID")}
                {input("from", "From", "datetime-local")}
                {input("to", "To", "datetime-local")}
                <button type="submit">Search</button>
              </form>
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
              {items === null && failure === null && <p aria-busy="true">Loading…</p>}
              {items !== null && items.length === 0 && <p>No records match.</p>}
              {items !== null && items.length > 0 && (
                <div className="table-scroll" tabIndex={0} role="region" aria-label="Records">
                  <table>
                    <caption>Newest first. Times are in UTC.</caption>
                    <thead>
                      <tr>
                        <th scope="col">Time</th>
                        <th scope="col">Action</th>
                        <th scope="col">Outcome</th>
                        <th scope="col">Actor</th>
                        <th scope="col">Target</th>
                        <th scope="col">Details</th>
                      </tr>
                    </thead>
                    <tbody>
                      {items.map((e) => (
                        <tr key={e.id}>
                          <td className="nowrap">{e.occurredAt.replace("T", " ").slice(0, 19)}</td>
                          <td>{e.action}</td>
                          <td>
                            <StatusBadge status={e.outcome} />
                          </td>
                          <td>
                            {e.actorType} {e.actorId !== undefined && <code>{e.actorId}</code>}
                          </td>
                          <td>
                            {e.targetType} {e.targetId !== undefined && <code>{e.targetId}</code>}
                          </td>
                          <td>
                            <details>
                              <summary>Details</summary>
                              <p>
                                Correlation ID <code>{e.correlationId}</code>
                              </p>
                              {e.ip !== undefined && <p>Client address {e.ip}</p>}
                              <pre>{JSON.stringify(e.data, null, 2)}</pre>
                            </details>
                          </td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </div>
              )}
              {next !== null && (
                <button type="button" onClick={() => void load(filters, next)}>
                  Show older
                </button>
              )}
              </>
            ),
          },
          { id: "security", label: "Security events", content: <SecurityEvents client={client} organizationId={organizationId} /> },
        ]}
      />
    </section>
  );
}
