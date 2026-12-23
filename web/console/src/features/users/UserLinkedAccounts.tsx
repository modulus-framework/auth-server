// A user's accounts at external identity providers (FR-FED-004): see them (`user.read`), remove one (`user.update`). The server refuses to remove the only way to sign in.
import { createFederationClient, type LinkedAccount } from "@synvro/shared/api";
import { useEffect, useMemo, useState, type ReactNode } from "react";
import { rewriteToBff } from "../../lib/adminClient.js";
import { ConfirmDialog } from "../../ui/ConfirmDialog.js";
import { useUserApi, type UserActionContext } from "./UserActions.js";

export function UserLinkedAccounts({ userId, username, ...context }: UserActionContext & { userId: string; username: string }): ReactNode {
  const { organizationId, capabilities, getCsrfToken } = context;
  const { send, setNotice, busy, messages } = useUserApi(context);
  const client = useMemo(
    () => createFederationClient({ getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff((input, init) => globalThis.fetch(input, init)) }),
    [getCsrfToken],
  );
  const [links, setLinks] = useState<LinkedAccount[] | null>(null);
  const [unread, setUnread] = useState(false);
  const [removing, setRemoving] = useState<LinkedAccount | null>(null);
  const [reload, setReload] = useState(0);
  const canRemove = capabilities.includes("user.update");

  useEffect(() => {
    let cancelled = false;
    void client
      .GET("/admin/v1/organizations/{organizationId}/users/{userId}/linked-accounts", { params: { path: { organizationId, userId } } })
      .then(({ data, response }) => (response.ok && data !== undefined ? data.items : null))
      .catch(() => null)
      .then((items) => {
        if (cancelled) return;
        setUnread(items === null);
        setLinks(items);
      });
    return () => {
      cancelled = true;
    };
  }, [client, organizationId, userId, reload]);

  async function remove(link: LinkedAccount): Promise<void> {
    const done = await send<unknown>(() =>
      client.DELETE("/admin/v1/organizations/{organizationId}/users/{userId}/linked-accounts/{linkId}", { params: { path: { organizationId, userId, linkId: link.id } } }),
    );
    if (done === null) return;
    setNotice("Linked account removed.");
    setReload((r) => r + 1);
  }

  const name = (link: LinkedAccount): string => link.displayName ?? link.alias;

  return (
    <>
      {messages}
      {unread && <p role="alert">The linked accounts could not be read.</p>}
      {links !== null && links.length === 0 && <p>No linked accounts.</p>}
      {links !== null && links.length > 0 && (
        <table>
          <caption>Linked accounts of {username}</caption>
          <thead>
            <tr>
              <th scope="col">Provider</th>
              <th scope="col">Linked</th>
              {canRemove && <th scope="col">Actions</th>}
            </tr>
          </thead>
          <tbody>
            {links.map((link) => (
              <tr key={link.id}>
                <td>{name(link)}</td>
                <td>{link.linkedAt.slice(0, 10)}</td>
                {canRemove && (
                  <td>
                    <button type="button" disabled={busy} aria-label={`Remove link to ${name(link)}`} onClick={() => setRemoving(link)}>
                      Remove
                    </button>
                  </td>
                )}
              </tr>
            ))}
          </tbody>
        </table>
      )}
      {removing !== null && (
        <ConfirmDialog
          open
          onOpenChange={(open) => {
            if (!open) setRemoving(null);
          }}
          title={`Remove the link to ${name(removing)}?`}
          body="They can no longer sign in with that account. Sessions that are open now stay open."
          confirmationText={username}
          confirmLabel="Remove link"
          onConfirm={() => {
            void remove(removing);
          }}
        />
      )}
    </>
  );
}
