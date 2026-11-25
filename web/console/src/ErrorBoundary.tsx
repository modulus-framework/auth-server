// Error boundary (FR-CON-005): shows a stable message and the correlation id so
// users can quote it. Never renders secrets or stack traces to the end user.
import { Component, type ReactNode } from "react";

interface Props {
  children: ReactNode;
  renderMessage?: (correlationId: string) => ReactNode;
}

interface State {
  correlationId: string | null;
}

export class ErrorBoundary extends Component<Props, State> {
  state: State = { correlationId: null };

  static getDerivedStateFromError(): State {
    return { correlationId: crypto.randomUUID() };
  }

  render(): ReactNode {
    if (this.state.correlationId !== null) {
      return (
        this.props.renderMessage?.(this.state.correlationId) ?? (
          <div role="alert" className="error-boundary">
            <p>Something went wrong. Please try again.</p>
            <p>
              Error reference: <code>{this.state.correlationId}</code>
            </p>
          </div>
        )
      );
    }
    return this.props.children;
  }
}
