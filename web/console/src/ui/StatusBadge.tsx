// A state by its name from the state machines, with a colour that only repeats what the word says.
import type { ReactNode } from "react";

const TONES: Record<string, string> = { Active: "ok", Disabled: "bad", Suspended: "bad", Deactivated: "bad", Locked: "warn", Invited: "warn", Pending: "warn", Retiring: "warn", Revoked: "bad", success: "ok", failure: "bad", denied: "warn", Sent: "ok", Failed: "bad", medium: "warn", high: "bad", critical: "bad" };

export function StatusBadge({ status }: { status: string }): ReactNode {
  return <span className={`badge ${TONES[status] ?? ""}`}>{status}</span>;
}
