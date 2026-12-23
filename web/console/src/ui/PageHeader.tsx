// The head of a screen: the way back, the title, what it is for, and what can be done with the whole of it.
import type { ReactNode } from "react";

export interface PageHeaderProps {
  id?: string;
  title: string;
  description?: string;
  /** Shown above the title on a page inside a screen. */
  back?: { label: string; onClick: () => void };
  actions?: ReactNode;
}

export function PageHeader({ id, title, description, back, actions }: PageHeaderProps): ReactNode {
  return (
    <div className="page-header">
      <div>
        {back !== undefined && (
          <p className="breadcrumb">
            <button type="button" className="link" onClick={back.onClick}>
              {back.label}
            </button>{" "}
            <span aria-hidden="true">/</span>
          </p>
        )}
        <h2 id={id}>{title}</h2>
        {description !== undefined && <p className="description">{description}</p>}
      </div>
      {actions !== undefined && <div className="actions">{actions}</div>}
    </div>
  );
}
