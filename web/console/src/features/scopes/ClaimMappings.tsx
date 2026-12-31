// The claim mappings of a scope (spec 008 FR-APP-005, AS-APP-34): each row is a claim that takes a user attribute or a fixed text, number or boolean. The server decides which names are allowed.
import type { ScopeClaim } from "@synvro/shared/api";
import type { ReactNode } from "react";

export type ClaimRow = { claim: string; kind: "attribute" | "constant"; attribute: string; type: "text" | "number" | "boolean"; value: string };

const NEW_ROW: ClaimRow = { claim: "", kind: "attribute", attribute: "", type: "text", value: "" };

export function toRows(claims: readonly ScopeClaim[]): ClaimRow[] {
  return claims.map((c) => ({
    claim: c.claim,
    kind: c.kind,
    attribute: c.attribute ?? "",
    type: typeof c.value === "number" ? "number" : typeof c.value === "boolean" ? "boolean" : "text",
    value: c.value === undefined ? "" : String(c.value),
  }));
}

export function toClaims(rows: readonly ClaimRow[]): ScopeClaim[] {
  return rows.map((r) =>
    r.kind === "attribute"
      ? { claim: r.claim.trim(), kind: r.kind, attribute: r.attribute.trim() }
      : { claim: r.claim.trim(), kind: r.kind, value: r.type === "number" ? Number(r.value) : r.type === "boolean" ? r.value !== "false" : r.value },
  );
}

export function ClaimMappings({ rows, onChange }: { rows: ClaimRow[]; onChange: (rows: ClaimRow[]) => void }): ReactNode {
  const set = (index: number, change: Partial<ClaimRow>) => onChange(rows.map((row, i) => (i === index ? { ...row, ...change } : row)));
  return (
    <>
      <p>
        Claims are added to the tokens and userinfo of applications given this scope. A user attribute releases data about the person, so changing claims asks you to sign in again, and
        people who already consented are not asked again.
      </p>
      {rows.map((row, index) => (
        <fieldset key={index}>
          <legend>Claim {index + 1}</legend>
          <label>
            Claim name
            <input value={row.claim} onChange={(e) => set(index, { claim: e.target.value })} maxLength={64} pattern="[a-z0-9_]+" title="Lower-case letters, digits and _" required />
          </label>
          <label>
            Source
            <select value={row.kind} onChange={(e) => set(index, { kind: e.target.value as ClaimRow["kind"] })}>
              <option value="attribute">User attribute</option>
              <option value="constant">Fixed value</option>
            </select>
          </label>
          {row.kind === "attribute" ? (
            <label>
              User attribute
              <input value={row.attribute} onChange={(e) => set(index, { attribute: e.target.value })} maxLength={64} required />
            </label>
          ) : (
            <>
              <label>
                Value type
                <select value={row.type} onChange={(e) => set(index, { type: e.target.value as ClaimRow["type"], value: e.target.value === "boolean" ? "true" : "" })}>
                  <option value="text">Text</option>
                  <option value="number">Number</option>
                  <option value="boolean">True or false</option>
                </select>
              </label>
              <label>
                Value
                {row.type === "boolean" ? (
                  <select value={row.value} onChange={(e) => set(index, { value: e.target.value })}>
                    <option value="true">true</option>
                    <option value="false">false</option>
                  </select>
                ) : (
                  <input type={row.type === "number" ? "number" : "text"} step="any" value={row.value} onChange={(e) => set(index, { value: e.target.value })} maxLength={1024} required />
                )}
              </label>
            </>
          )}
          <button type="button" aria-label={`Remove claim ${index + 1}`} onClick={() => onChange(rows.filter((_, i) => i !== index))}>
            Remove
          </button>
        </fieldset>
      ))}
      <button type="button" disabled={rows.length >= 10} onClick={() => onChange([...rows, NEW_ROW])}>
        Add claim
      </button>
    </>
  );
}
