// Primary navigation, grouped by what the screens are about. Only the routes the caller may use are given to it (FR-CON-002).
import type { ReactNode } from "react";
import type { ConsoleRoute } from "../app/nav.js";
import { NavIcon } from "./icons.js";

const GROUPS: [string, string[]][] = [
  ["Platform", ["dashboard", "organizations", "admins"]],
  ["Identity", ["users", "units", "groups", "roles"]],
  ["Access", ["applications", "resources", "scopes", "identity-providers", "keys"]],
  ["Organization", ["settings", "notifications", "audit"]],
];

export function Sidebar({ routes, current, label }: { routes: readonly ConsoleRoute[]; current: string | undefined; label: (key: string) => string }): ReactNode {
  return (
    <nav className="sidebar" aria-label="Primary">
      {GROUPS.map(([title, ids]) => {
        const group = routes.filter((r) => ids.includes(r.id));
        return group.length === 0 ? null : (
          <div key={title}>
            <p className="nav-group">{title}</p>
            <ul>
              {group.map((r) => (
                <li key={r.id} aria-current={r.id === current ? "page" : undefined}>
                  <a href={r.id === "dashboard" ? "/console/" : `/console/#${r.path.slice(1)}`}>
                    <NavIcon id={r.id} />
                    {label(r.labelKey)}
                  </a>
                </li>
              ))}
            </ul>
          </div>
        );
      })}
    </nav>
  );
}
