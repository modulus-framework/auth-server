// Units (FR-ORG-001, FR-ORG-002, FR-ORG-005, spec 005): the tree, its members, invitations and the MFA rule. The server decides what a unit administrator may see and change.
import { createAdminUnitsClient, createAdminUsersClient, type CsrfProvider, type Unit, type UnitMember } from "@synvro/shared/api";
import { useCallback, useEffect, useMemo, useState, type FormEvent, type ReactNode } from "react";
import { rewriteToBff } from "../../lib/adminClient.js";
import { ConfirmDialog } from "../../ui/ConfirmDialog.js";
import { PageHeader } from "../../ui/PageHeader.js";
import { StatusBadge } from "../../ui/StatusBadge.js";
import { Tabs } from "../../ui/Tabs.js";
import { MoveForm } from "../../ui/MoveForm.js";
import { PeopleList } from "../../ui/PeopleList.js";
import { readAll, signInAgain, subtree, treeOrder, useAdminChange, type Person } from "../../lib/useAdminChange.js";

export interface UnitsScreenProps {
  organizationId: string;
  getCsrfToken: CsrfProvider;
  capabilities: readonly string[];
  reauthenticate?: () => Promise<void>;
  refreshSession?: () => Promise<void>;
}

const noRefresh = async (): Promise<void> => undefined;

interface Selected {
  unit: Unit;
  etag: string;
  members: UnitMember[];
  mfaRequired: boolean;
}

export function UnitsScreen({ organizationId, getCsrfToken, capabilities, reauthenticate = signInAgain, refreshSession = noRefresh }: UnitsScreenProps): ReactNode {
  const options = useMemo(() => ({ getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff((input, init) => globalThis.fetch(input, init)) }), [getCsrfToken]);
  const client = useMemo(() => createAdminUnitsClient(options), [options]);
  const usersClient = useMemo(() => createAdminUsersClient(options), [options]);
  const { change, fail, busy, messages } = useAdminChange(reauthenticate, refreshSession);
  const can = (permission: string): boolean => capabilities.includes(permission);
  const readsUsers = capabilities.includes("user.read");

  const [units, setUnits] = useState<Unit[] | null>(null);
  const [people, setPeople] = useState<Person[]>([]);
  const [selected, setSelected] = useState<Selected | null>(null);
  const [name, setName] = useState("");
  const [parent, setParent] = useState("");
  const [newName, setNewName] = useState("");
  const [email, setEmail] = useState("");
  const [inviteRole, setInviteRole] = useState("member");
  const [deleting, setDeleting] = useState<Unit | null>(null);
  const [creating, setCreating] = useState(false);
  const [filter, setFilter] = useState("");
  // Invitations sent since the screen was opened. The server keeps no address and has no list of them, so only these can be revoked here.
  const [sent, setSent] = useState<{ id: string; unitId: string; email: string }[]>([]);

  const load = useCallback(async (): Promise<void> => {
    try {
      const all = await readAll<Unit>((cursor) => client.GET("/admin/v1/organizations/{organizationId}/units", { params: { path: { organizationId }, query: cursor === undefined ? {} : { cursor } } }));
      if ("items" in all) setUnits(all.items);
      else fail(all.error, all.response.status);
    } catch {
      fail(null, 0);
    }
  }, [client, organizationId, fail]);

  useEffect(() => {
    void load();
  }, [load]);

  useEffect(() => {
    if (!readsUsers) return;
    void (async () => {
      try {
        const all = await readAll<{ id?: string; username?: string }>((cursor) =>
          usersClient.GET("/admin/v1/organizations/{organizationId}/users", { params: { path: { organizationId }, query: cursor === undefined ? {} : { cursor } } }),
        );
        if ("items" in all) setPeople(all.items.map((u) => ({ id: u.id ?? "", name: u.username ?? u.id ?? "" })));
      } catch {
        // Without names the ids are shown.
      }
    })();
  }, [usersClient, organizationId, readsUsers]);

  const open = useCallback(
    async (unitId: string): Promise<void> => {
      const path = { organizationId, unitId };
      try {
        const [unit, members, policy] = await Promise.all([
          client.GET("/admin/v1/organizations/{organizationId}/units/{unitId}", { params: { path } }),
          readAll<UnitMember>((cursor) => client.GET("/admin/v1/organizations/{organizationId}/units/{unitId}/members", { params: { path, query: cursor === undefined ? {} : { cursor } } })),
          client.GET("/admin/v1/organizations/{organizationId}/units/{unitId}/policy", { params: { path } }),
        ]);
        if (unit.data === undefined) return fail(unit.error, unit.response.status);
        if (!("items" in members)) return fail(members.error, members.response.status);
        if (policy.data === undefined) return fail(policy.error, policy.response.status);
        setSelected({ unit: unit.data, etag: unit.response.headers.get("etag") ?? "", members: members.items, mfaRequired: policy.data.mfaRequired === true });
        setNewName(unit.data.name);
      } catch {
        fail(null, 0);
      }
    },
    [client, organizationId, fail],
  );

  async function create(event: FormEvent): Promise<void> {
    event.preventDefault();
    const key = crypto.randomUUID();
    const body = parent === "" ? { name } : { name, parentId: parent };
    if (await change(() => client.POST("/admin/v1/organizations/{organizationId}/units", { params: { path: { organizationId }, header: { "Idempotency-Key": key } }, body }), `Unit ${name} created.`)) {
      setName("");
      setParent("");
      setCreating(false);
      await load();
    }
  }

  async function patch(body: { name?: string; status?: "Active" | "Disabled"; parentId?: string | null }, done: string): Promise<void> {
    if (selected === null) return;
    const unitId = selected.unit.id;
    if (await change(() => client.PATCH("/admin/v1/organizations/{organizationId}/units/{unitId}", { params: { path: { organizationId, unitId }, header: { "If-Match": selected.etag } }, body }), done)) {
      await load();
    }
    // Also after a refusal: a stale version is replaced by the current one.
    await open(unitId);
  }

  async function remove(unit: Unit): Promise<boolean> {
    const ok = await change(() => client.DELETE("/admin/v1/organizations/{organizationId}/units/{unitId}", { params: { path: { organizationId, unitId: unit.id } } }), `Unit ${unit.name} deleted.`);
    if (ok) {
      setSelected(null);
      await load();
    }
    setDeleting(null);
    return true;
  }

  async function invite(unitId: string): Promise<void> {
    const address = email;
    const key = crypto.randomUUID();
    let id: string | undefined;
    const ok = await change(async () => {
      const answer = await client.POST("/admin/v1/organizations/{organizationId}/units/{unitId}/invitations", {
        params: { path: { organizationId, unitId }, header: { "Idempotency-Key": key } },
        body: { email: address, role: inviteRole },
      });
      id = answer.data?.id;
      return answer;
    }, `Invitation sent to ${address}.`);
    if (!ok) return;
    setEmail("");
    // A new invitation to the same address replaces the earlier one.
    const made = id;
    if (made !== undefined) setSent((all) => [...all.filter((i) => i.unitId !== unitId || i.email !== address), { id: made, unitId, email: address }]);
  }

  async function revoke(unitId: string, invitationId: string): Promise<void> {
    const path = { organizationId, unitId, invitationId };
    if (await change(() => client.DELETE("/admin/v1/organizations/{organizationId}/units/{unitId}/invitations/{invitationId}", { params: { path } }), "Invitation revoked.")) {
      setSent((all) => all.filter((i) => i.id !== invitationId));
    }
  }

  const rows = useMemo(() => treeOrder(units ?? []), [units]);

  const shown = rows.filter(({ item }) => item.name.toLocaleLowerCase().includes(filter.trim().toLocaleLowerCase()));
  const list = () => {
    setSelected(null);
    setCreating(false);
  };

  return (
    <section aria-labelledby="units-heading">
      {creating ? (
        <PageHeader id="units-heading" title="New unit" back={{ label: "Units", onClick: list }} />
      ) : selected !== null ? (
        <PageHeader id="units-heading" title={`Unit ${selected.unit.name}`} back={{ label: "Units", onClick: list }} actions={<StatusBadge status={selected.unit.status} />} />
      ) : (
        <PageHeader
          id="units-heading"
          title="Units"
          description="The parts of your organization. A unit has members, its own administrators and may require two-step verification."
          actions={
            can("unit.create") && (
              <button type="button" className="primary" onClick={() => setCreating(true)}>
                New unit
              </button>
            )
          }
        />
      )}
      {messages}
      {units === null && <p aria-busy="true">Loading…</p>}
      {units !== null && !creating && selected === null && (
        <>
          {units.length === 0 ? (
            <p className="empty">No units yet.</p>
          ) : (
            <>
              <div className="toolbar">
                <label>
                  Filter units
                  <input type="search" value={filter} onChange={(e) => setFilter(e.target.value)} />
                </label>
              </div>
              <table>
                <caption className="sr-only">Units of this organization</caption>
                <thead>
                  <tr>
                    <th scope="col">Name</th>
                    <th scope="col">Status</th>
                    <th scope="col">Actions</th>
                  </tr>
                </thead>
                <tbody>
                  {shown.map(({ item, level }) => (
                    <tr key={item.id}>
                      <td>
                        <span style={{ paddingInlineStart: `${level * 1.5}rem` }}>{item.name}</span>
                      </td>
                      <td>
                        <StatusBadge status={item.status} />
                      </td>
                      <td>
                        <button type="button" aria-label={`Manage ${item.name}`} onClick={() => void open(item.id)}>
                          Manage
                        </button>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </>
          )}
        </>
      )}
      {units !== null && creating && (
        <form onSubmit={(e) => void create(e)}>
          <label>
            Unit name
            <input value={name} onChange={(e) => setName(e.target.value)} required autoComplete="off" />
          </label>
          <label>
            Inside
            <select value={parent} onChange={(e) => setParent(e.target.value)}>
              <option value="">(top level)</option>
              {rows.map(({ item }) => (
                <option key={item.id} value={item.id}>
                  {item.name}
                </option>
              ))}
            </select>
          </label>
          <button type="submit" disabled={busy}>
            Create unit
          </button>
          <button type="button" onClick={list}>
            Cancel
          </button>
        </form>
      )}
      {!creating && selected !== null && (
        <Tabs
          key={selected.unit.id}
          label="Unit"
          tabs={[
            {
              id: "members",
              label: "Members",
              content: (
                <div className="card">
                  <PeopleList
                    caption={`Members of ${selected.unit.name}`}
                    members={selected.members}
                    people={people}
                    canManage={can("unit.member.manage")}
                    busy={busy}
                    roles={["member", "unit-admin"]}
                    onAdd={async (userId, role) => {
                      const unitId = selected.unit.id;
                      const key = crypto.randomUUID();
                      const ok = await change(
                        () => client.POST("/admin/v1/organizations/{organizationId}/units/{unitId}/members", { params: { path: { organizationId, unitId }, header: { "Idempotency-Key": key } }, body: { userId, role } }),
                        "Member added.",
                      );
                      if (ok) await open(unitId);
                      return ok;
                    }}
                    onRemove={(userId) => {
                      const unitId = selected.unit.id;
                      void change(
                        () => client.DELETE("/admin/v1/organizations/{organizationId}/units/{unitId}/members", { params: { path: { organizationId, unitId }, query: { userId } } }),
                        "Member removed.",
                      ).then(() => open(unitId));
                    }}
                  />
                  {can("unit.member.manage") && (
                    <form
                      onSubmit={(e) => {
                        e.preventDefault();
                        void invite(selected.unit.id);
                      }}
                    >
                      <label>
                        Invite by email
                        <input type="email" value={email} onChange={(e) => setEmail(e.target.value)} required autoComplete="off" />
                      </label>
                      <label>
                        Invite as
                        <select value={inviteRole} onChange={(e) => setInviteRole(e.target.value)}>
                          <option value="member">member</option>
                          <option value="unit-admin">unit-admin</option>
                        </select>
                      </label>
                      <button type="submit" disabled={busy}>
                        Send invitation
                      </button>
                    </form>
                  )}
                  {can("unit.member.manage") && sent.some((i) => i.unitId === selected.unit.id) && (
                    <>
                      <h3>Invitations sent just now</h3>
                      <ul>
                        {sent
                          .filter((i) => i.unitId === selected.unit.id)
                          .map((i) => (
                            <li key={i.id}>
                              {i.email}{" "}
                              <button type="button" disabled={busy} aria-label={`Revoke invitation to ${i.email}`} onClick={() => void revoke(i.unitId, i.id)}>
                                Revoke
                              </button>
                            </li>
                          ))}
                      </ul>
                    </>
                  )}
                </div>
              ),
            },
            {
              id: "security",
              label: "Security",
              content: (
                <div className="card">
                  <label>
                    <input
                      type="checkbox"
                      checked={selected.mfaRequired}
                      disabled={busy || !can("unit.policy.manage")}
                      onChange={(e) => {
                        const mfaRequired = e.target.checked;
                        const unitId = selected.unit.id;
                        void change(
                          () => client.PUT("/admin/v1/organizations/{organizationId}/units/{unitId}/policy", { params: { path: { organizationId, unitId } }, body: { mfaRequired } }),
                          "Policy saved.",
                        ).then(() => open(unitId));
                      }}
                    />
                    Require two-step verification of members, including those of units below
                  </label>
                </div>
              ),
            },
            {
              id: "settings",
              label: "Settings",
              content: (
                <div className="card">
                  {can("unit.update") && (
                    <>
                      <form
                        onSubmit={(e) => {
                          e.preventDefault();
                          void patch({ name: newName }, "Unit renamed.");
                        }}
                      >
                        <label>
                          New name
                          <input value={newName} onChange={(e) => setNewName(e.target.value)} required autoComplete="off" />
                        </label>
                        <button type="submit" disabled={busy}>
                          Rename
                        </button>
                        <button type="button" disabled={busy} onClick={() => void patch({ status: selected.unit.status === "Active" ? "Disabled" : "Active" }, "Status changed.")}>
                          {selected.unit.status === "Active" ? "Disable unit" : "Enable unit"}
                        </button>
                      </form>
                      <MoveForm
                        key={`${selected.unit.id}-${selected.etag}`}
                        places={rows.filter(({ item }) => !subtree(units ?? [], selected.unit.id).has(item.id)).map(({ item }) => item)}
                        parentId={selected.unit.parentId}
                        submitLabel="Move unit"
                        busy={busy}
                        onMove={(parentId) => void patch({ parentId }, "Unit moved.")}
                      />
                    </>
                  )}
                  {can("unit.delete") && (
                    <button type="button" className="danger" disabled={busy} onClick={() => setDeleting(selected.unit)}>
                      Delete unit
                    </button>
                  )}
                </div>
              ),
            },
          ]}
        />
      )}
      {deleting !== null && (
        <ConfirmDialog
          open
          onOpenChange={(o) => {
            if (!o) setDeleting(null);
          }}
          title={`Delete unit ${deleting.name}`}
          body="A unit with members or units below it is not deleted."
          confirmationText={deleting.name}
          confirmLabel="Delete unit"
          onConfirm={() => remove(deleting)}
        />
      )}
    </section>
  );
}
