// FR-APP-009: a platform owner replaces the secret of one organization's Console or Account Portal client. The secret never reaches the browser.
import { createAdminApplicationsClient, type CsrfProvider } from "@synvro/shared/api";
import { useMemo, useState, type ReactNode } from "react";
import { rewriteToBff } from "../../lib/adminClient.js";
import { ConfirmDialog } from "../../ui/ConfirmDialog.js";
import { useApi } from "./OrganizationSafeguards.js";

const CLIENTS = [
  { client: "console", label: "Console" },
  { client: "account-portal", label: "Account Portal" },
] as const;

export interface SystemClientSecretsProps {
  organization: { id: string; slug: string; name: string };
  getCsrfToken: CsrfProvider;
  reauthenticate?: () => Promise<void>;
  refreshSession?: () => Promise<void>;
  close: () => void;
}

export function SystemClientSecrets(props: SystemClientSecretsProps): ReactNode {
  const { organization, getCsrfToken, close } = props;
  const { change, messages } = useApi(props);
  const applications = useMemo(
    () => createAdminApplicationsClient({ getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff((input, init) => globalThis.fetch(input, init)) }),
    [getCsrfToken],
  );
  const [leaked, setLeaked] = useState(false);
  const [pending, setPending] = useState<(typeof CLIENTS)[number] | null>(null);

  return (
    <section aria-labelledby="system-secrets-heading">
      <h3 id="system-secrets-heading">Client secrets of {organization.name}</h3>
      <p>A new secret is stored in the vault and is never shown. The old one keeps working for 24 hours.</p>
      {messages}
      <label>
        <input type="checkbox" checked={leaked} onChange={(e) => setLeaked(e.target.checked)} /> The old secret leaked: stop it at once
      </label>
      {CLIENTS.map((c) => (
        <button key={c.client} type="button" onClick={() => setPending(c)}>
          Replace {c.label} secret
        </button>
      ))}
      <button type="button" onClick={close}>
        Close
      </button>
      {pending !== null && (
        <ConfirmDialog
          open={true}
          onOpenChange={(open) => {
            if (!open) setPending(null);
          }}
          title={`Replace ${pending.label} secret of ${organization.name}`}
          body={leaked ? "The old secret stops now. A sign-in under way may fail once." : "The old secret keeps working for 24 hours."}
          confirmationText={organization.slug}
          confirmLabel="Replace secret"
          onConfirm={async () => {
            await change(
              () => applications.POST("/admin/v1/organizations/{organizationId}/system-clients/{client}:rotate-secret", { params: { path: { organizationId: organization.id, client: pending.client } }, body: { overlapHours: leaked ? 0 : 24 } }),
              `${pending.label} secret replaced.`,
            );
            setPending(null);
          }}
        />
      )}
    </section>
  );
}
