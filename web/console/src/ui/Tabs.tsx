// Tabs as in the ARIA pattern: one is in the tab order, the arrow keys move between them, and only the chosen panel is rendered.
import { useId, useState, type KeyboardEvent, type ReactNode } from "react";

export interface Tab {
  id: string;
  label: string;
  content: ReactNode;
}

export function Tabs({ label, tabs }: { label: string; tabs: Tab[] }): ReactNode {
  const base = useId();
  const [chosen, setChosen] = useState(tabs[0]?.id);
  const current = tabs.find((t) => t.id === chosen) ?? tabs[0];
  if (current === undefined) return null;

  function move(event: KeyboardEvent<HTMLDivElement>): void {
    const rtl = document.documentElement.dir === "rtl";
    const step = event.key === (rtl ? "ArrowLeft" : "ArrowRight") ? 1 : event.key === (rtl ? "ArrowRight" : "ArrowLeft") ? -1 : 0;
    if (step === 0) return;
    event.preventDefault();
    const next = tabs[(tabs.indexOf(current!) + step + tabs.length) % tabs.length]!;
    setChosen(next.id);
    document.getElementById(`${base}-tab-${next.id}`)?.focus();
  }

  return (
    <>
      <div role="tablist" aria-label={label} onKeyDown={move}>
        {tabs.map((t) => (
          <button key={t.id} id={`${base}-tab-${t.id}`} type="button" role="tab" aria-selected={t.id === current.id} aria-controls={`${base}-panel`} tabIndex={t.id === current.id ? 0 : -1} onClick={() => setChosen(t.id)}>
            {t.label}
          </button>
        ))}
      </div>
      <div role="tabpanel" id={`${base}-panel`} aria-labelledby={`${base}-tab-${current.id}`}>
        {current.content}
      </div>
    </>
  );
}
