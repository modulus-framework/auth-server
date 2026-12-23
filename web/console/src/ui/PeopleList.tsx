// The members of a unit or a group, with a box to add one. Names come from the user list when the caller may read it; otherwise ids are shown and typed.
import { useState, type FormEvent, type ReactNode } from "react";
import type { Person } from "../lib/useAdminChange.js";

export interface PeopleListProps {
  caption: string;
  members: { userId: string; role?: string }[];
  people: Person[];
  canManage: boolean;
  busy: boolean;
  /** Offered when membership carries a role. */
  roles?: string[];
  onAdd: (userId: string, role: string) => Promise<boolean>;
  onRemove: (userId: string) => void;
}

export function PeopleList({ caption, members, people, canManage, busy, roles, onAdd, onRemove }: PeopleListProps): ReactNode {
  const [userId, setUserId] = useState("");
  const [role, setRole] = useState(roles?.[0] ?? "");
  const nameOf = (id: string): string => people.find((p) => p.id === id)?.name ?? id;

  async function add(event: FormEvent): Promise<void> {
    event.preventDefault();
    if (await onAdd(userId, role)) setUserId("");
  }

  return (
    <>
      <table>
        <caption>{caption}</caption>
        <thead>
          <tr>
            <th scope="col">Person</th>
            {roles !== undefined && <th scope="col">Role</th>}
            <th scope="col">Actions</th>
          </tr>
        </thead>
        <tbody>
          {members.map((m) => (
            <tr key={m.userId}>
              <td>{nameOf(m.userId)}</td>
              {roles !== undefined && <td>{m.role}</td>}
              <td>
                {canManage && (
                  <button type="button" disabled={busy} aria-label={`Remove ${nameOf(m.userId)}`} onClick={() => onRemove(m.userId)}>
                    Remove
                  </button>
                )}
              </td>
            </tr>
          ))}
        </tbody>
      </table>
      {members.length === 0 && <p>No members.</p>}
      {canManage && (
        <form onSubmit={(e) => void add(e)}>
          {people.length > 0 ? (
            <label>
              Person to add
              <select value={userId} onChange={(e) => setUserId(e.target.value)} required>
                <option value="">Choose…</option>
                {people
                  .filter((p) => !members.some((m) => m.userId === p.id))
                  .map((p) => (
                    <option key={p.id} value={p.id}>
                      {p.name}
                    </option>
                  ))}
              </select>
            </label>
          ) : (
            <label>
              User id to add
              <input value={userId} onChange={(e) => setUserId(e.target.value)} required autoComplete="off" />
            </label>
          )}
          {roles !== undefined && (
            <label>
              Role in the unit
              <select value={role} onChange={(e) => setRole(e.target.value)}>
                {roles.map((r) => (
                  <option key={r} value={r}>
                    {r}
                  </option>
                ))}
              </select>
            </label>
          )}
          <button type="submit" disabled={busy}>
            Add member
          </button>
        </form>
      )}
    </>
  );
}
