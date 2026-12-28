// Navigation icons: 20px line drawings, decorative only (the link text is the name).
import type { ReactNode } from "react";

const PATHS: Record<string, string> = {
  dashboard: "M3 3h6v6H3zM11 3h6v4h-6zM11 9h6v8h-6zM3 11h6v6H3z",
  organizations: "M3 17V4h8v13M11 8h6v9M2 17h16M6 7h2M6 10h2M6 13h2M13.5 11h1M13.5 14h1",
  admins: "M10 2l6 2.5v5c0 4-2.6 6.8-6 8.5-3.4-1.7-6-4.5-6-8.5v-5zM7.5 10l2 2 3.5-4",
  users: "M10 9a3.2 3.2 0 100-6.4 3.2 3.2 0 000 6.4zM4 17c.5-3.5 3-5.3 6-5.3s5.5 1.8 6 5.3",
  units: "M7.5 3h5v4h-5zM2.5 13h5v4h-5zM12.5 13h5v4h-5zM10 7v3M5 13v-3h10v3",
  groups: "M7.5 9a2.8 2.8 0 100-5.6 2.8 2.8 0 000 5.6zM2.5 16.5c.4-3 2.4-4.7 5-4.7s4.6 1.7 5 4.7M13 4a2.6 2.6 0 010 4.8M14.5 12c1.7.6 2.8 2.2 3 4.5",
  roles: "M12.5 3a4.5 4.5 0 00-4.3 5.8L3 14v3h3v-2h2v-2h2l1.2-1.2A4.5 4.5 0 1012.5 3zM13.8 6.2h.01",
  applications: "M3 4h14v12H3zM3 7.5h14M5.5 5.8h.01M7.5 5.8h.01",
  scopes: "M15 7a4 4 0 1 1-3.5 5.9L8 16.5H5.5v-2.6l5.2-5.2A4 4 0 0 1 15 7zM15.5 10.5h.01",
  resources: "M4 5c0-1.3 2.7-2.3 6-2.3s6 1 6 2.3-2.7 2.3-6 2.3S4 6.300 4 5zM4 5v10c0 1.3 2.7 2.3 6 2.3s6-1 6-2.3V5M4 10c0 1.300 2.700 2.300 6 2.300s6-1 6-2.300",
  "identity-providers": "M8 4H4v12h4M12 6l4 4-4 4M16 10H7",
  keys: "M7 13.500a3.500 3.500 0 100-7 3.500 3.500 0 000 7zM10.500 10H18M15 10v3M17.500 10v2",
  settings: "M3 6h9M16 6h1M14 4v4M3 14h1M8 14h9M6 12v4",
  notifications: "M3 5h14v10H3zM3 6l7 5 7-5",
  audit: "M5 2.500h7l3.500 3.500v11.500H5zM12 2.500V6h3.500M7.500 10h5M7.500 13h5",
};

export function NavIcon({ id }: { id: string }): ReactNode {
  return (
    <svg className="nav-icon" viewBox="0 0 20 20" aria-hidden="true" focusable="false">
      <path d={PATHS[id] ?? "M4 4h12v12H4z"} />
    </svg>
  );
}
