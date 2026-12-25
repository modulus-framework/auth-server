// Security events (FR-AUD-005, spec 015): what the server noticed in the organization's records, newest first. Ids and counts only.
import { type AuditPaths, type createAuditClient } from "@synvro/shared/api";
import { parseProblem } from "@synvro/shared/problem-details";
import { useCallback, useEffect, useState, type ReactNode } from "react";
import { StatusBadge } from "../../ui/StatusBadge.js";

type Listing = AuditPaths["/admin/v1/organizations/{organizationId}/security-events"]["get"];
type SecurityEvent = NonNullable<Listing["responses"]["200"]["content"]["application/json"]["items"]>[number];

const NAMES: Record<string, string> = {
  login_failure_burst: "Many failed sign-ins on one account",
  refresh_reuse_detected: "Used refresh token presented again",
  key_revoked: "Signing key revoked",
};

export function SecurityEvents({ client, organizationId }: { client: ReturnType<typeof createAuditClient>; organizationId: string }): ReactNode {
  const [severity, setSeverity] = useState("");
  const [items, setItems] = useState<SecurityEvent[] | null>(null);
  const [next, setNext] = useState<string | null>(null);
  const [failure, setFailure] = useState<{ title: string; correlationId?: string } | null>(null);

  const load = useCallback(
    async (cursor?: string): Promise<void> => {
      setFailure(null);
      const fail = (error: unknown, status: number): void => {
        const p = parseProblem(error, status);
        setFailure({ title: p.title, ...(p.correlationId !== undefined ? { correlationId: p.correlationId } : {}) });
      };
      try {
        const { data, error, response } = await client.GET("/admin/v1/organizations/{organizationId}/security-events", {
          params: { path: { organizationId }, query: { ...(severity === "" ? {} : { severity }), ...(cursor === undefined ? {} : { cursor }) } },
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
    [client, organizationId, severity],
  );

  useEffect(() => {
    void load();
  }, [load]);

  return (
    <>
      <div className="filters">
        <label>
          Severity
          <select
            value={severity}
            onChange={(e) => {
              setItems(null);
              setNext(null);
              setSeverity(e.target.value);
            }}
          >
            <option value="">Any</option>
            {["info", "low", "medium", "high", "critical"].map((level) => (
              <option key={level} value={level}>
                {level}
              </option>
            ))}
          </select>
        </label>
      </div>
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
      {items !== null && items.length === 0 && <p>No security events.</p>}
      {items !== null && items.length > 0 && (
        <div className="table-scroll" tabIndex={0} role="region" aria-label="Security events">
          <table>
            <caption>Newest first. Times are in UTC.</caption>
            <thead>
              <tr>
                <th scope="col">Time</th>
                <th scope="col">What happened</th>
                <th scope="col">Severity</th>
                <th scope="col">Concerns</th>
                <th scope="col">Details</th>
              </tr>
            </thead>
            <tbody>
              {items.map((e) => (
                <tr key={e.id}>
                  <td className="nowrap">{e.occurredAt.replace("T", " ").slice(0, 19)}</td>
                  <td>{NAMES[e.type] ?? e.type}</td>
                  <td>
                    <StatusBadge status={e.severity} />
                  </td>
                  <td>{e.subject && <code>{e.subject}</code>}</td>
                  <td>
                    <details>
                      <summary>Details</summary>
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
        <button type="button" onClick={() => void load(next)}>
          Show older
        </button>
      )}
    </>
  );
}
