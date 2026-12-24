// Claim mappers of one provider (FR-FED-006): which claims are copied into custom attributes of the people who sign in with it. Saved as a whole set.
import { createFederationClient } from "@synvro/shared/api";
import { useEffect, useState, type FormEvent, type ReactNode } from "react";

export interface Mapper {
  sourceClaim: string;
  targetAttribute: string;
  mode: "import" | "sync-on-login";
}

type Client = ReturnType<typeof createFederationClient>;

export interface ProviderMappersProps {
  client: Client;
  organizationId: string;
  alias: string;
  canManage: boolean;
  busy: boolean;
  /** The screen's own state change: CSRF, step-up and failures are handled there. */
  change: (call: () => Promise<{ data?: unknown; error?: unknown; response: Response }>) => Promise<boolean>;
  saved: () => void;
}

export function ProviderMappers({ client, organizationId, alias, canManage, busy, change, saved }: ProviderMappersProps): ReactNode {
  const [mappers, setMappers] = useState<Mapper[] | null>(null);
  const [unread, setUnread] = useState(false);
  const path = { organizationId, alias };

  useEffect(() => {
    let cancelled = false;
    void client
      .GET("/admin/v1/organizations/{organizationId}/identity-providers/{alias}/mappers", { params: { path: { organizationId, alias } } })
      .then(({ data, response }) => (response.ok && data !== undefined ? (data.mappers as unknown as Mapper[]) : null))
      .catch(() => null)
      .then((read) => {
        if (cancelled) return;
        setUnread(read === null);
        setMappers(read);
      });
    return () => {
      cancelled = true;
    };
  }, [client, organizationId, alias]);

  async function save(event: FormEvent): Promise<void> {
    event.preventDefault();
    const body = { mappers: (mappers ?? []).map((m) => ({ ...m, sourceClaim: m.sourceClaim.trim(), targetAttribute: m.targetAttribute.trim() })) };
    if (await change(() => client.PUT("/admin/v1/organizations/{organizationId}/identity-providers/{alias}/mappers", { params: { path }, body }))) saved();
  }

  const set = (index: number, part: Partial<Mapper>): void => setMappers((held) => (held ?? []).map((m, i) => (i === index ? { ...m, ...part } : m)));

  return (
    <form aria-labelledby="mappers-heading" onSubmit={(e) => void save(e)}>
      <h2 id="mappers-heading">Attribute mappers</h2>
      <p>Copy a claim of the provider into a custom attribute. Username, email, roles and status cannot be set this way.</p>
      {unread && <p role="alert">The mappers could not be read.</p>}
      {mappers !== null && mappers.length === 0 && <p>No mappers.</p>}
      {(mappers ?? []).map((m, i) => (
        <fieldset key={i} disabled={!canManage}>
          <legend>Mapper {i + 1}</legend>
          <label>
            Claim
            <input value={m.sourceClaim} onChange={(e) => set(i, { sourceClaim: e.target.value })} required maxLength={128} />
          </label>
          <label>
            Attribute
            <input value={m.targetAttribute} onChange={(e) => set(i, { targetAttribute: e.target.value })} required maxLength={64} />
          </label>
          <label>
            Written
            <select value={m.mode} onChange={(e) => set(i, { mode: e.target.value as Mapper["mode"] })}>
              <option value="import">When the account is created</option>
              <option value="sync-on-login">At every sign-in</option>
            </select>
          </label>
          <button type="button" aria-label={`Remove mapper ${i + 1}`} onClick={() => setMappers((held) => (held ?? []).filter((_, j) => j !== i))}>
            Remove
          </button>
        </fieldset>
      ))}
      {canManage && mappers !== null && (
        <p>
          <button type="button" disabled={mappers.length >= 20} onClick={() => setMappers([...mappers, { sourceClaim: "", targetAttribute: "", mode: "import" }])}>
            Add mapper
          </button>
          <button type="submit" disabled={busy}>
            Save mappers
          </button>
        </p>
      )}
    </form>
  );
}
