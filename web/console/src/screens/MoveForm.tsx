// Moves a unit or a group: inside another one, or to the top.
import { useState, type ReactNode } from "react";

export interface MoveFormProps {
  /** Where it may go; the current parent is chosen at first. */
  places: { id: string; name: string }[];
  parentId: string | null | undefined;
  submitLabel: string;
  busy: boolean;
  onMove: (parentId: string | null) => void;
}

export function MoveForm({ places, parentId, submitLabel, busy, onMove }: MoveFormProps): ReactNode {
  const current = parentId ?? "";
  const [target, setTarget] = useState(current);
  return (
    <form
      onSubmit={(e) => {
        e.preventDefault();
        onMove(target === "" ? null : target);
      }}
    >
      <label>
        Move inside
        <select value={target} onChange={(e) => setTarget(e.target.value)}>
          <option value="">(top level)</option>
          {places.map((p) => (
            <option key={p.id} value={p.id}>
              {p.name}
            </option>
          ))}
        </select>
      </label>
      <button type="submit" disabled={busy || target === current}>
        {submitLabel}
      </button>
    </form>
  );
}
