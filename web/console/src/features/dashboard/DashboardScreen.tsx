// Dashboard (FR-CON-004): platform stats from /admin/v1/platform/stats (module 002).
import { parseProblem } from "@synvro/shared/problem-details";
import { useEffect, useMemo, useState, type ReactNode } from "react";
import type { CsrfProvider } from "@synvro/shared/api";
import { createProxiedAdminPlatformClient } from "../../lib/adminClient.js";
import { PageHeader } from "../../ui/PageHeader.js";

interface Stats {
  [key: string]: unknown;
}

export function DashboardScreen({ getCsrfToken }: { getCsrfToken: CsrfProvider }): ReactNode {
  const [stats, setStats] = useState<Stats | null>(null);
  const [problem, setProblem] = useState<{ title: string; correlationId?: string } | null>(null);
  const [unavailable, setUnavailable] = useState(false);
  const client = useMemo(() => createProxiedAdminPlatformClient({ getCsrfToken }), [getCsrfToken]);

  useEffect(() => {
    let cancelled = false;
    void (async () => {
      const res = await client.GET("/admin/v1/platform/stats");
      if (cancelled) return;
      if (res.response.status === 404) {
        setUnavailable(true); // module 002 statistics are not built yet
        return;
      }
      if (res.error !== undefined) {
        const p = parseProblem(res.error ?? null, res.response.status, res.response.headers.get("retry-after") ?? undefined);
        setProblem({ title: p.title, ...(p.correlationId !== undefined ? { correlationId: p.correlationId } : {}) });
        return;
      }
      setStats((res.data ?? {}) as Stats);
    })();
    return () => {
      cancelled = true;
    };
  }, [client]);

  if (problem !== null) {
    return (
      <div role="alert">
        <p>{problem.title}</p>
        {problem.correlationId !== undefined && (
          <p>
            Error reference: <code>{problem.correlationId}</code>
          </p>
        )}
      </div>
    );
  }

  if (unavailable) {
    return (
      <section aria-labelledby="dashboard-heading">
        <PageHeader id="dashboard-heading" title="Dashboard" />
        <p>Platform statistics are not available yet.</p>
      </section>
    );
  }

  if (stats === null) {
    return <p aria-busy="true">Loading…</p>;
  }

  return (
    <section aria-labelledby="dashboard-heading">
      <PageHeader id="dashboard-heading" title="Dashboard" />
      <dl>
        {Object.entries(stats).map(([key, value]) => (
          <div key={key}>
            <dt>{key}</dt>
            <dd>{typeof value === "object" ? JSON.stringify(value) : String(value)}</dd>
          </div>
        ))}
      </dl>
    </section>
  );
}
