// Groups (FR-ORG-003, FR-ORG-004, spec 005): the tree, its members and the roles a group gives. Whoever is in a group inside another holds the outer group's roles too.
import { createAdminApplicationsClient, createAdminRolesClient, createAdminUnitsClient, createAdminUsersClient, type CsrfProvider, type Group, type Role } from "@synvro/shared/api";
import { useCallback, useEffect, useMemo, useState, type FormEvent, type ReactNode } from "react";
import { rewriteToBff } from "../../lib/adminClient.js";
import { ConfirmDialog } from "../../ui/ConfirmDialog.js";
import { MoveForm } from "../../ui/MoveForm.js";
import { PeopleList } from "../../ui/PeopleList.js";
import { readAll, signInAgain, subtree, treeOrder, useAdminChange, type Person } from "../../lib/useAdminChange.js";

export interface GroupsScreenProps {
  organizationId: string;
  getCsrfToken: CsrfProvider;
  capabilities: readonly string[];
  reauthenticate?: () => Promise<void>;
  refreshSession?: () => Promise<void>;
}

const noRefresh = async (): Promise<void> => undefined;

interface Selected {
  group: Group;
  members: { userId: string }[];
  roleIds: string[];
  rolesEtag: string;
  /** The group's own version, for a move; the role and application lists have their own. */
  etag: string;
  /** Absent when the caller may not read applications. */
  applications?: { ids: string[]; etag: string };
}

export function GroupsScreen({ organizationId, getCsrfToken, capabilities, reauthenticate = signInAgain, refreshSession = noRefresh }: GroupsScreenProps): ReactNode {
  const options = useMemo(() => ({ getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff((input, init) => globalThis.fetch(input, init)) }), [getCsrfToken]);
  const client = useMemo(() => createAdminUnitsClient(options), [options]);
  const usersClient = useMemo(() => createAdminUsersClient(options), [options]);
  const rolesClient = useMemo(() => createAdminRolesClient(options), [options]);
  const applicationsClient = useMemo(() => createAdminApplicationsClient(options), [options]);
  const { change, fail, busy, messages } = useAdminChange(reauthenticate, refreshSession);
  const can = (permission: string): boolean => capabilities.includes(permission);
  const readsUsers = capabilities.includes("user.read");
  const readsRoles = capabilities.includes("role.read");
  const readsApplications = capabilities.includes("app.read");

  const [groups, setGroups] = useState<Group[] | null>(null);
  const [people, setPeople] = useState<Person[]>([]);
  const [roles, setRoles] = useState<Role[]>([]);
  const [applications, setApplications] = useState<{ id: string; name: string }[]>([]);
  const [selected, setSelected] = useState<Selected | null>(null);
  const [name, setName] = useState("");
  const [parent, setParent] = useState("");
  const [deleting, setDeleting] = useState<Group | null>(null);

  const load = useCallback(async (): Promise<void> => {
    try {
      const all = await readAll<Group>((cursor) => client.GET("/admin/v1/organizations/{organizationId}/groups", { params: { path: { organizationId }, query: cursor === undefined ? {} : { cursor } } }));
      if ("items" in all) setGroups(all.items);
      else fail(all.error, all.response.status);
    } catch {
      fail(null, 0);
    }
  }, [client, organizationId, fail]);

  useEffect(() => {
    void load();
  }, [load]);

  useEffect(() => {
    void (async () => {
      try {
        if (readsUsers) {
          const all = await readAll<{ id?: string; username?: string }>((cursor) =>
            usersClient.GET("/admin/v1/organizations/{organizationId}/users", { params: { path: { organizationId }, query: cursor === undefined ? {} : { cursor } } }),
          );
          if ("items" in all) setPeople(all.items.map((u) => ({ id: u.id ?? "", name: u.username ?? u.id ?? "" })));
        }
        if (readsRoles) {
          const all = await readAll<Role>((cursor) => rolesClient.GET("/admin/v1/organizations/{organizationId}/roles", { params: { path: { organizationId }, query: cursor === undefined ? {} : { cursor } } }));
          if ("items" in all) setRoles(all.items);
        }
        if (readsApplications) {
          const all = await readAll<{ id: string; name: string }>((cursor) =>
            applicationsClient.GET("/admin/v1/organizations/{organizationId}/applications", { params: { path: { organizationId }, query: cursor === undefined ? {} : { cursor } } }),
          );
          if ("items" in all) setApplications(all.items);
        }
      } catch {
        fail(null, 0);
      }
    })();
  }, [usersClient, rolesClient, applicationsClient, organizationId, readsUsers, readsRoles, readsApplications, fail]);

  const open = useCallback(
    async (groupId: string): Promise<void> => {
      const path = { organizationId, groupId };
      try {
        const [group, members, assigned, apps] = await Promise.all([
          client.GET("/admin/v1/organizations/{organizationId}/groups/{groupId}", { params: { path } }),
          readAll<{ userId: string }>((cursor) => client.GET("/admin/v1/organizations/{organizationId}/groups/{groupId}/members", { params: { path, query: cursor === undefined ? {} : { cursor } } })),
          client.GET("/admin/v1/organizations/{organizationId}/groups/{groupId}/role-assignments", { params: { path } }),
          readsApplications ? client.GET("/admin/v1/organizations/{organizationId}/groups/{groupId}/application-assignments", { params: { path } }) : Promise.resolve(null),
        ]);
        if (group.data === undefined) return fail(group.error, group.response.status);
        if (!("items" in members)) return fail(members.error, members.response.status);
        if (assigned.data === undefined) return fail(assigned.error, assigned.response.status);
        if (apps !== null && apps.data === undefined) return fail(apps.error, apps.response.status);
        setSelected({
          group: group.data,
          members: members.items,
          roleIds: assigned.data.ids,
          rolesEtag: assigned.response.headers.get("etag") ?? "",
          etag: group.response.headers.get("etag") ?? "",
          ...(apps?.data !== undefined ? { applications: { ids: apps.data.ids, etag: apps.response.headers.get("etag") ?? "" } } : {}),
        });
      } catch {
        fail(null, 0);
      }
    },
    [client, organizationId, readsApplications, fail],
  );

  async function create(event: FormEvent): Promise<void> {
    event.preventDefault();
    const key = crypto.randomUUID();
    const body = parent === "" ? { name } : { name, parentId: parent };
    if (await change(() => client.POST("/admin/v1/organizations/{organizationId}/groups", { params: { path: { organizationId }, header: { "Idempotency-Key": key } }, body }), `Group ${name} created.`)) {
      setName("");
      setParent("");
      await load();
    }
  }

  async function remove(group: Group): Promise<boolean> {
    if (await change(() => client.DELETE("/admin/v1/organizations/{organizationId}/groups/{groupId}", { params: { path: { organizationId, groupId: group.id } } }), `Group ${group.name} deleted.`)) {
      setSelected(null);
      await load();
    }
    setDeleting(null);
    return true;
  }

  const rows = useMemo(() => treeOrder(groups ?? []), [groups]);
  // organization-owner and the platform's roles are never held by a group; the server refuses them, so they are not offered.
  const offered = roles.filter((r) => r.id !== "organization-owner" && r.id !== "unit-admin" && !r.id.startsWith("platform-"));

  return (
    <section aria-labelledby="groups-heading">
      <h2 id="groups-heading">Groups</h2>
      {messages}
      {groups === null && <p aria-busy="true">Loading…</p>}
      {groups !== null && (
        <table>
          <caption>Groups of this organization</caption>
          <thead>
            <tr>
              <th scope="col">Name</th>
              <th scope="col">Actions</th>
            </tr>
          </thead>
          <tbody>
            {rows.map(({ item, level }) => (
              <tr key={item.id}>
                <td>
                  <span style={{ paddingInlineStart: `${level * 1.5}rem` }}>{item.name}</span>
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
      )}
      {groups !== null && can("group.create") && (
        <form onSubmit={(e) => void create(e)}>
          <h3>Create a group</h3>
          <label>
            Group name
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
            Create group
          </button>
        </form>
      )}
      {selected !== null && (
        <section aria-labelledby="group-heading">
          <h3 id="group-heading">Group {selected.group.name}</h3>
          <PeopleList
            caption={`Members of ${selected.group.name}`}
            members={selected.members}
            people={people}
            canManage={can("group.member.manage")}
            busy={busy}
            onAdd={async (userId) => {
              const groupId = selected.group.id;
              const key = crypto.randomUUID();
              const ok = await change(
                () => client.POST("/admin/v1/organizations/{organizationId}/groups/{groupId}/members", { params: { path: { organizationId, groupId }, header: { "Idempotency-Key": key } }, body: { userId } }),
                "Member added.",
              );
              if (ok) await open(groupId);
              return ok;
            }}
            onRemove={(userId) => {
              const groupId = selected.group.id;
              void change(
                () => client.DELETE("/admin/v1/organizations/{organizationId}/groups/{groupId}/members", { params: { path: { organizationId, groupId }, query: { userId } } }),
                "Member removed.",
              ).then(() => open(groupId));
            }}
          />
          {readsRoles && (
            <fieldset disabled={busy || !can("role.assign")}>
              <legend>Roles given to everyone in this group</legend>
              {offered.map((role) => (
                <label key={role.id}>
                  <input
                    type="checkbox"
                    checked={selected.roleIds.includes(role.id)}
                    onChange={(e) => {
                      const groupId = selected.group.id;
                      const ids = e.target.checked ? [...selected.roleIds, role.id] : selected.roleIds.filter((x) => x !== role.id);
                      void change(
                        () => client.PUT("/admin/v1/organizations/{organizationId}/groups/{groupId}/role-assignments", { params: { path: { organizationId, groupId }, header: { "If-Match": selected.rolesEtag } }, body: { ids } }),
                        "Roles saved.",
                      ).then(() => open(groupId));
                    }}
                  />
                  {role.name}
                </label>
              ))}
            </fieldset>
          )}
          {selected.applications !== undefined && (
            <fieldset disabled={busy || !can("app.assign")}>
              <legend>Applications assigned to everyone in this group</legend>
              <p className="help">This matters for applications that only let their assigned groups sign in.</p>
              {applications.map((application) => (
                <label key={application.id}>
                  <input
                    type="checkbox"
                    checked={selected.applications?.ids.includes(application.id) === true}
                    onChange={(e) => {
                      const groupId = selected.group.id;
                      const current = selected.applications ?? { ids: [], etag: "" };
                      const ids = e.target.checked ? [...current.ids, application.id] : current.ids.filter((x) => x !== application.id);
                      void change(
                        () => client.PUT("/admin/v1/organizations/{organizationId}/groups/{groupId}/application-assignments", { params: { path: { organizationId, groupId }, header: { "If-Match": current.etag } }, body: { ids } }),
                        "Applications saved.",
                      ).then(() => open(groupId));
                    }}
                  />
                  {application.name}
                </label>
              ))}
            </fieldset>
          )}
          {can("group.update") && (
            <MoveForm
              key={`${selected.group.id}-${selected.etag}`}
              // A group stays in the organization or unit it was made in.
              places={rows.filter(({ item }) => item.unitId === selected.group.unitId && !subtree(groups ?? [], selected.group.id).has(item.id)).map(({ item }) => item)}
              parentId={selected.group.parentId}
              submitLabel="Move group"
              busy={busy}
              onMove={(parentId) => {
                const groupId = selected.group.id;
                void change(
                  () => client.PATCH("/admin/v1/organizations/{organizationId}/groups/{groupId}", { params: { path: { organizationId, groupId }, header: { "If-Match": selected.etag } }, body: { parentId } }),
                  "Group moved.",
                )
                  .then(load)
                  .then(() => open(groupId));
              }}
            />
          )}
          {can("group.delete") && (
            <button type="button" disabled={busy} onClick={() => setDeleting(selected.group)}>
              Delete group
            </button>
          )}
        </section>
      )}
      {deleting !== null && (
        <ConfirmDialog
          open
          onOpenChange={(o) => {
            if (!o) setDeleting(null);
          }}
          title={`Delete group ${deleting.name}`}
          body="Its members lose the roles it gives at their next request."
          confirmationText={deleting.name}
          confirmLabel="Delete group"
          onConfirm={() => remove(deleting)}
        />
      )}
    </section>
  );
}
