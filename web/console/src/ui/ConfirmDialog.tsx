// Typed confirmation dialog for destructive actions (FR-CON-005): Radix Dialog,
// keyboard-accessible, the confirm button stays disabled until the required text
// is typed exactly (case-sensitive). Never pre-fills; never remembers the value.
import * as Dialog from "@radix-ui/react-dialog";
import { useEffect, useState, type ReactNode } from "react";

export interface ConfirmDialogProps {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  title: string;
  body: string;
  /** Text the user must type exactly before the confirm button enables. */
  confirmationText: string;
  confirmLabel: string;
  cancelLabel?: string;
  /**
   * Runs when confirmed. Return false to keep the dialog open (e.g. the server
   * asked for step-up; the caller retries after re-authentication).
   */
  onConfirm: () => boolean | void | Promise<boolean | void>;
  /** Optional extra field (e.g. the reason the API requires), gated like the typed text. */
  extraField?: {
    label: string;
    value: string;
    onValueChange: (value: string) => void;
    required?: boolean;
  };
  /** Optional unchecked box for a choice that widens the action (never pre-checked). */
  option?: { label: string; checked: boolean; onCheckedChange: (checked: boolean) => void };
}

export function ConfirmDialog({
  open,
  onOpenChange,
  title,
  body,
  confirmationText,
  confirmLabel,
  cancelLabel = "Cancel",
  onConfirm,
  extraField,
  option,
}: ConfirmDialogProps): ReactNode {
  const [typed, setTyped] = useState("");

  // Radix hides the page behind the dialog from assistive technology; inert also takes its controls out of the focus order.
  useEffect(() => {
    const page = open ? document.getElementById("root") : null;
    page?.setAttribute("inert", "");
    return () => page?.removeAttribute("inert");
  }, [open]);

  return (
    <Dialog.Root open={open} onOpenChange={onOpenChange}>
      <Dialog.Portal>
        <Dialog.Overlay className="confirm-dialog-overlay" />
        <Dialog.Content className="confirm-dialog" role="alertdialog">
          <Dialog.Title>{title}</Dialog.Title>
          <Dialog.Description>{body}</Dialog.Description>
          <p>
            Type <strong>{confirmationText}</strong> to confirm.
          </p>
          <input
            type="text"
            value={typed}
            onChange={(e) => setTyped(e.target.value)}
            aria-label={`Type ${confirmationText} to confirm`}
            autoComplete="off"
            spellCheck={false}
          />
          {extraField !== undefined && (
            <p>
              <label htmlFor="confirm-extra-field">{extraField.label}</label>
              <textarea
                id="confirm-extra-field"
                value={extraField.value}
                onChange={(e) => extraField.onValueChange(e.target.value)}
                rows={2}
              />
            </p>
          )}
          {option !== undefined && (
            <p>
              <label>
                <input type="checkbox" checked={option.checked} onChange={(e) => option.onCheckedChange(e.target.checked)} /> {option.label}
              </label>
            </p>
          )}
          <div>
            <Dialog.Close asChild>
              <button type="button">{cancelLabel}</button>
            </Dialog.Close>
            <button
              type="button"
              disabled={
                typed !== confirmationText ||
                (extraField !== undefined && extraField.required === true && extraField.value.trim().length === 0)
              }
              onClick={async () => {
                const confirmed = await onConfirm();
                if (confirmed !== false) {
                  onOpenChange(false);
                }
              }}
            >
              {confirmLabel}
            </button>
          </div>
        </Dialog.Content>
      </Dialog.Portal>
    </Dialog.Root>
  );
}
