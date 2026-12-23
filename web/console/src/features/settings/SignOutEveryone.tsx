// Sign out everyone in the organization (FR-SES-013, `session.revoke_all`): for an incident. Typed confirmation, a reason and step-up.
import { createSessionsClient, type CsrfProvider } from "@synvro/shared/api";
import { useMemo, useState, type ReactNode } from "react";
import { rewriteToBff } from "../../lib/adminClient.js";
import { ConfirmDialog } from "../../ui/ConfirmDialog.js";
import { useUserApi } from "../users/UserActions.js";

export interface SignOutEveryoneProps {
  organizationId: string;
  organizationName: string;
  getCsrfToken: CsrfProvider;
  refreshSession: () => Promise<void>;
  reauthenticate?: () => Promise<void>;
  /** False when a platform owner signs out another organization: they are not one of its people, so "you included" would be wrong. Default true. */
  ownOrganization?: boolean;
}

async function signInAgain(): Promise<void> {
  window.location.assign(`/bff/login?returnTo=${encodeURIComponent(window.location.pathname)}&reauthenticate=true`);
}

export function SignOutEveryone({ organizationId, organizationName, getCsrfToken, refreshSession, reauthenticate = signInAgain, ownOrganization = true }: SignOutEveryoneProps): ReactNode {
  const { send, setNotice, busy, messages } = useUserApi({ organizationId, getCsrfToken, capabilities: [], reauthenticate, refreshSession, changed: () => undefined });
  const client = useMemo(
    () => createSessionsClient({ getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff((input, init) => globalThis.fetch(input, init)) }),
    [getCsrfToken],
  );
  const [open, setOpen] = useState(false);
  const [reason, setReason] = useState("");

  async function run(): Promise<void> {
    const done = await send(() => client.POST("/admin/v1/organizations/{organizationId}/sessions:revoke-all", { params: { path: { organizationId } }, body: { reason } }));
    if (done?.data !== undefined) {
      setNotice(`Everyone is signed out: ${done.data.sessions} sessions ended.`);
    }
  }

  return (
    <section aria-labelledby="sign-out-heading">
      <h3 id="sign-out-heading">Sign out everyone</h3>
      <p>Ends every session and token of every person in this organization{ownOrganization ? ", you included" : ""}. They can sign in again. Applications that check access tokens themselves accept them for up to 10 minutes.</p>
      {messages}
      <button
        type="button"
        disabled={busy}
        onClick={() => {
          setReason("");
          setOpen(true);
        }}
      >
        Sign out everyone
      </button>
      {open && (
        <ConfirmDialog
          open
          onOpenChange={setOpen}
          title={`Sign out everyone in ${organizationName}?`}
          body="Use it when sessions may be in the wrong hands. It is recorded in the audit trail."
          confirmationText={organizationName}
          confirmLabel="Sign out everyone"
          extraField={{ label: "Reason", value: reason, onValueChange: setReason, required: true }}
          onConfirm={() => {
            void run();
          }}
        />
      )}
    </section>
  );
}
