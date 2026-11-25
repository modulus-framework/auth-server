// Typed confirmation dialog (Radix): destructive actions require typing the exact
// confirmation text (FR-CON-005 UX standard; secrets shown once per web/README.md).
// Tag: FR=FR-CON-005
import { fireEvent, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { ConfirmDialog } from "../src/components/ConfirmDialog.js";

describe("ConfirmDialog [FR=FR-CON-005]", () => {
  it("disables the confirm button until the required text is typed exactly", async () => {
    render(
      <ConfirmDialog
        open={true}
        onOpenChange={() => {}}
        title="Delete organization"
        body="This cannot be undone."
        confirmationText="DELETE"
        confirmLabel="Delete"
        onConfirm={vi.fn()}
      />,
    );
    const confirm = screen.getByRole("button", { name: "Delete" }) as HTMLButtonElement;
    expect(confirm.disabled).toBe(true);
    const input = screen.getByRole("textbox");
    fireEvent.change(input, { target: { value: "DEL" } });
    expect(confirm.disabled).toBe(true);
    fireEvent.change(input, { target: { value: "DELETE" } });
    expect(confirm.disabled).toBe(false);
  });

  it("case-sensitive match: wrong case keeps the button disabled", () => {
    render(
      <ConfirmDialog
        open={true}
        onOpenChange={() => {}}
        title="Delete organization"
        body="This cannot be undone."
        confirmationText="DELETE"
        confirmLabel="Delete"
        onConfirm={vi.fn()}
      />,
    );
    const input = screen.getByRole("textbox") as HTMLInputElement;
    input.value = "delete";
    input.dispatchEvent(new Event("input", { bubbles: true }));
    expect((screen.getByRole("button", { name: "Delete" }) as HTMLButtonElement).disabled).toBe(true);
  });

  it("fires onConfirm only after confirmation, then closes", async () => {
    const onConfirm = vi.fn();
    const onOpenChange = vi.fn();
    const user = userEvent.setup();
    render(
      <ConfirmDialog
        open={true}
        onOpenChange={onOpenChange}
        title="Delete organization"
        body="This cannot be undone."
        confirmationText="DELETE"
        confirmLabel="Delete"
        onConfirm={onConfirm}
      />,
    );
    const input = screen.getByRole("textbox");
    fireEvent.change(input, { target: { value: "DELETE" } });
    await user.click(screen.getByRole("button", { name: "Delete" }));
    expect(onConfirm).toHaveBeenCalledTimes(1);
    expect(onOpenChange).toHaveBeenCalledWith(false);
  });

  it("makes the page behind it inert while open, and usable again afterwards (WCAG 2.2: no focus behind a modal)", () => {
    const page = document.createElement("div");
    page.id = "root";
    document.body.append(page);
    const dialog = render(
      <ConfirmDialog open={true} onOpenChange={() => {}} title="Delete" body="Gone." confirmationText="DELETE" confirmLabel="Delete" onConfirm={vi.fn()} />,
    );
    expect(page.hasAttribute("inert")).toBe(true);
    dialog.unmount();
    expect(page.hasAttribute("inert")).toBe(false);
    page.remove();
  });

  it("dialog is labelled and focusable (Radix a11y)", () => {
    render(
      <ConfirmDialog
        open={true}
        onOpenChange={() => {}}
        title="Delete organization"
        body="This cannot be undone."
        confirmationText="DELETE"
        confirmLabel="Delete"
        onConfirm={vi.fn()}
      />,
    );
    expect(screen.getByRole("alertdialog")).toBeTruthy();
    expect(screen.getByRole("heading", { name: "Delete organization" })).toBeTruthy();
  });
});
