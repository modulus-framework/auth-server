// Organization settings screen (FR-CON-004, AS-CON-11) and its concurrent-edit conflict (FR-CON-005, AS-CON-06).
import axe from "axe-core";
import { cleanup, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { setupServer } from "msw/node";
import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import { App } from "../src/app/App.js";
import { SettingsScreen, type SettingsScreenProps } from "../src/features/settings/SettingsScreen.js";

/** Holds values the screen does not offer: they must survive a save untouched. */
function document() {
  return {
    password: { minLength: 14 },
    mfa: { required: false },
    session: { absoluteLifetimeMinutes: 600 },
    registration: { enabled: false, invitationLifetimeDays: 5, somethingElse: "kept" },
    recovery: { enabled: true },
    allowedOrigins: ["https://app.acme.example"],
    email: { fromName: "Acme" },
    settingsVersion: 1,
  };
}

let stored = document();
let version = 3;
const puts: { ifMatch: string | null; csrf: string | null; body: unknown }[] = [];

const server = setupServer(
  http.get("*/bff/api/organizations/t-1/settings", () => HttpResponse.json(stored, { headers: { ETag: `"${version}"` } })),
  http.put("*/bff/api/organizations/t-1/settings", async ({ request }) => {
    const body = (await request.json()) as ReturnType<typeof document>;
    const ifMatch = request.headers.get("if-match");
    puts.push({ ifMatch, csrf: request.headers.get("x-csrf-token"), body });
    if (ifMatch !== `"${version}"`) {
      return HttpResponse.json({ status: 409, code: "settings.stale_version", title: "The settings were changed by someone else; reload and retry.", correlationId: "corr-409" }, { status: 409 });
    }
    stored = body;
    version += 1;
    return HttpResponse.json(stored, { headers: { ETag: `"${version}"` } });
  }),
);

beforeAll(() => server.listen());
beforeEach(() => {
  stored = document();
  version = 3;
  puts.length = 0;
});
afterEach(() => {
  cleanup();
  server.resetHandlers();
  window.location.hash = "";
});
afterAll(() => server.close());

function show(props: Partial<SettingsScreenProps> = {}) {
  return render(<SettingsScreen organizationId="t-1" canUpdate isPlatform={false} getCsrfToken={() => "tok"} {...props} />);
}

const mfa = () => screen.getByRole("checkbox", { name: /two-step verification/i }) as HTMLInputElement;
const selfRegistration = () => screen.getByRole("checkbox", { name: /create their own account/i }) as HTMLInputElement;
const days = () => screen.getByRole("spinbutton", { name: /invitation/i }) as HTMLInputElement;
const passwordLength = () => screen.getByRole("spinbutton", { name: "Minimum password length" }) as HTMLInputElement;
const history = () => screen.getByRole("spinbutton", { name: "Passwords that cannot be reused" }) as HTMLInputElement;
const lifetime = () => screen.getByRole("spinbutton", { name: "Sign-in session lifetime (minutes)" }) as HTMLInputElement;
const idle = () => screen.getByRole("spinbutton", { name: "Idle timeout (minutes)" }) as HTMLInputElement;
const maxSessions = () => screen.getByRole("spinbutton", { name: "Sessions one person may hold at once" }) as HTMLInputElement;
const strategy = () => screen.getByRole("combobox", { name: "At the limit" }) as HTMLSelectElement;
const expiry = () => screen.getByRole("spinbutton", { name: "Password expiry (days)" }) as HTMLInputElement;
const save = () => screen.getByRole("button", { name: "Save changes" }) as HTMLButtonElement;
const loaded = () => screen.findByRole("heading", { name: "Organization settings" });

describe("organization settings [FR=FR-CON-004] [AS=AS-CON-11]", () => {
  it("offers only the settings that are enforced, with their stored values", async () => {
    show();
    await loaded();

    expect(mfa().checked).toBe(false);
    expect(selfRegistration().checked).toBe(false);
    expect(days().value).toBe("5");
    expect(passwordLength().value).toBe("14");
    expect(screen.getAllByRole("checkbox")).toHaveLength(3);
    expect(lifetime().value).toBe("600");
    expect(screen.getAllByRole("spinbutton")).toHaveLength(10);
    expect(idle().value).toBe(""); // not chosen: the platform's 60 minutes apply
    expect(maxSessions().value).toBe(""); // not chosen: no limit
    expect(strategy().disabled).toBe(true);
    expect(expiry().value).toBe("");
    expect(history().value).toBe("5");
    expect(screen.queryByText(/origin|recovery|issuer/i)).toBeNull();
    expect(save().disabled).toBe(true);
  });

  it("shows the defaults for values that were never stored", async () => {
    stored = { ...document(), registration: { enabled: false } as ReturnType<typeof document>["registration"] };

    show();
    await loaded();

    expect(selfRegistration().checked).toBe(false);
    expect(days().value).toBe("7");
    expect(save().disabled).toBe(true);
  });

  it("shows 720 minutes when no session lifetime was ever stored [AS=AS-SES-18]", async () => {
    stored = { ...document(), session: {} as ReturnType<typeof document>["session"] };

    show();
    await loaded();

    expect(lifetime().value).toBe("720");
    expect(save().disabled).toBe(true);
  });

  it("saves a session lifetime as a number and says that open sessions are affected [AS=AS-SES-18]", async () => {
    const user = userEvent.setup();
    show();
    await loaded();

    expect(screen.getByText(/a shorter time also ends sessions already open, yours included/i)).toBeDefined();
    await user.clear(lifetime());
    await user.type(lifetime(), "480");
    await user.click(save());

    expect(await screen.findByText("Settings saved.")).toBeDefined();
    expect(puts[0]!.body).toEqual({ ...document(), session: { absoluteLifetimeMinutes: 480 } });
  });

  it("saves an idle timeout, and removes it when the field is emptied [AS=AS-SES-02]", async () => {
    const user = userEvent.setup();
    show();
    await loaded();

    await user.type(idle(), "30");
    await user.click(save());
    expect(await screen.findByText("Settings saved.")).toBeDefined();
    expect(puts[0]!.body).toEqual({ ...document(), session: { absoluteLifetimeMinutes: 600, idleTimeoutMinutes: 30 } });

    await user.clear(idle());
    await user.click(save());
    await waitFor(() => expect(puts).toHaveLength(2));
    expect(puts[1]!.body).toEqual({ ...document(), session: { absoluteLifetimeMinutes: 600 } });
  });

  it.each(["4", "43201", "1.5", "0"])("does not save an idle timeout of '%s' minutes [AS=AS-SES-02]", async (value) => {
    const user = userEvent.setup();
    show();
    await loaded();

    await user.type(idle(), value);

    expect(save().disabled).toBe(true);
    expect(idle().getAttribute("aria-invalid")).toBe("true");
  });

  it("saves a limit of sessions with its strategy, and removes both when the limit is emptied [AS=AS-SES-03]", async () => {
    const user = userEvent.setup();
    show();
    await loaded();

    await user.type(maxSessions(), "2");
    expect(strategy().disabled).toBe(false);
    expect(strategy().value).toBe("evict-oldest");
    await user.selectOptions(strategy(), "block");
    await user.click(save());
    expect(await screen.findByText("Settings saved.")).toBeDefined();
    expect(puts[0]!.body).toEqual({ ...document(), session: { absoluteLifetimeMinutes: 600, maxConcurrentSessions: 2, concurrentSessionStrategy: "block" } });

    await user.clear(maxSessions());
    await user.click(save());
    await waitFor(() => expect(puts).toHaveLength(2));
    expect(puts[1]!.body).toEqual({ ...document(), session: { absoluteLifetimeMinutes: 600 } });
  });

  it("shows a stored limit and strategy [AS=AS-SES-03]", async () => {
    stored = { ...document(), session: { absoluteLifetimeMinutes: 600, maxConcurrentSessions: 3, concurrentSessionStrategy: "block" } as ReturnType<typeof document>["session"] };

    show();
    await loaded();

    expect(maxSessions().value).toBe("3");
    expect(strategy().value).toBe("block");
    expect(save().disabled).toBe(true);
  });

  it.each(["0", "101", "1.5"])("does not save a limit of '%s' sessions [AS=AS-SES-03]", async (value) => {
    const user = userEvent.setup();
    show();
    await loaded();

    await user.type(maxSessions(), value);

    expect(save().disabled).toBe(true);
    expect(maxSessions().getAttribute("aria-invalid")).toBe("true");
  });

  it.each(["0", "4", "43201", "1.5", ""])("does not save a session lifetime of '%s' minutes [AS=AS-SES-18]", async (value) => {
    const user = userEvent.setup();
    show();
    await loaded();

    await user.clear(lifetime());
    if (value !== "") await user.type(lifetime(), value);

    expect(save().disabled).toBe(true);
    expect(screen.getByText("Enter a whole number from 5 to 43200.")).toBeDefined();
    expect(lifetime().getAttribute("aria-invalid")).toBe("true");
  });

  it("saves a shorter token lifetime as a number and removes the section when emptied [AS=AS-OID-07]", async () => {
    const user = userEvent.setup();
    show();
    await loaded();
    const access = screen.getByRole("spinbutton", { name: "Access token lifetime (minutes)" });

    await user.type(access, "11");
    expect(access.getAttribute("aria-invalid")).toBe("true");
    expect(save().disabled).toBe(true);
    await user.clear(access);
    await user.type(access, "5");
    await user.click(save());
    await screen.findByText("Settings saved.");
    await user.clear(access);
    await user.click(save());

    await vi.waitFor(() => expect(puts).toHaveLength(2));
    expect(puts[0]!.body).toEqual({ ...document(), tokens: { accessTokenMinutes: 5 } });
    expect(puts[1]!.body).toEqual(document());
  });

  it("saves with the ETag it read and leaves every other value as it was", async () => {
    const user = userEvent.setup();
    show();
    await loaded();

    await user.click(mfa());
    await user.click(save());

    expect(await screen.findByText("Settings saved.")).toBeDefined();
    expect(puts).toEqual([{ ifMatch: '"3"', csrf: "tok", body: { ...document(), mfa: { required: true } } }]);

    // The next save carries the new ETag.
    await user.click(selfRegistration());
    await user.click(save());

    await waitFor(() => expect(puts).toHaveLength(2));
    expect(puts[1]!.ifMatch).toBe('"4"');
    expect(await screen.findByText("Settings saved.")).toBeDefined();
  });

  it.each(["0", "8", "2.5", ""])("does not save an invitation lifetime of '%s' days", async (value) => {
    const user = userEvent.setup();
    show();
    await loaded();

    await user.clear(days());
    if (value !== "") await user.type(days(), value);

    expect(save().disabled).toBe(true);
    expect(screen.getByText("Enter a whole number from 1 to 7.")).toBeDefined();
    expect(days().getAttribute("aria-invalid")).toBe("true");
  });

  it("saves a longer minimum password length as a number [AS=AS-USR-23]", async () => {
    const user = userEvent.setup();
    show();
    await loaded();

    await user.clear(passwordLength());
    await user.type(passwordLength(), "20");
    await user.click(save());

    expect(await screen.findByText("Settings saved.")).toBeDefined();
    expect(puts[0]!.body).toEqual({ ...document(), password: { minLength: 20 } });
  });

  // 10 and 11 could be stored before the minimum was enforced; the server now refuses them, so the screen says what to do.
  it.each(["11", "129", "12.5", ""])("does not save a minimum password length of '%s'", async (value) => {
    const user = userEvent.setup();
    show();
    await loaded();

    await user.clear(passwordLength());
    if (value !== "") await user.type(passwordLength(), value);

    expect(save().disabled).toBe(true);
    expect(screen.getByText("Enter a whole number from 12 to 128.")).toBeDefined();
    expect(passwordLength().getAttribute("aria-invalid")).toBe("true");
  });

  it("shows a stored password history and saves a new one as a number [AS=AS-USR-33]", async () => {
    stored = { ...document(), password: { minLength: 14, historyCount: 8 } as ReturnType<typeof document>["password"] };
    const user = userEvent.setup();
    show();
    await loaded();

    expect(history().value).toBe("8");
    expect(save().disabled).toBe(true);
    await user.clear(history());
    await user.type(history(), "24");
    await user.click(save());

    expect(await screen.findByText("Settings saved.")).toBeDefined();
    expect(puts[0]!.body).toEqual({ ...document(), password: { minLength: 14, historyCount: 24 } });
  });

  it.each(["4", "25", "5.5", ""])("does not save a password history of '%s' [AS=AS-USR-33]", async (value) => {
    const user = userEvent.setup();
    show();
    await loaded();

    await user.clear(history());
    if (value !== "") await user.type(history(), value);

    expect(save().disabled).toBe(true);
    expect(screen.getByText("Enter a whole number from 5 to 24.")).toBeDefined();
    expect(history().getAttribute("aria-invalid")).toBe("true");
  });

  it("saves a password expiry as a number [AS=AS-USR-44]", async () => {
    const user = userEvent.setup();
    show();
    await loaded();

    await user.type(expiry(), "90");
    await user.click(save());

    expect(await screen.findByText("Settings saved.")).toBeDefined();
    expect(puts[0]!.body).toEqual({ ...document(), password: { minLength: 14, expiryDays: 90 } });
    expect(expiry().value).toBe("90");
  });

  it("switches password expiry off by removing the setting [AS=AS-USR-43]", async () => {
    stored = { ...document(), password: { minLength: 14, expiryDays: 120 } as ReturnType<typeof document>["password"] };
    const user = userEvent.setup();
    show();
    await loaded();

    expect(expiry().value).toBe("120");
    await user.clear(expiry());
    await user.click(save());

    expect(await screen.findByText("Settings saved.")).toBeDefined();
    expect(puts[0]!.body).toEqual(document());
  });

  it.each(["29", "366", "90.5", "0"])("does not save a password expiry of '%s' days [AS=AS-USR-44]", async (value) => {
    const user = userEvent.setup();
    show();
    await loaded();

    await user.type(expiry(), value);

    expect(save().disabled).toBe(true);
    expect(expiry().getAttribute("aria-invalid")).toBe("true");
    expect(screen.getByText("Enter a whole number from 30 to 365, or leave it empty.")).toBeDefined();
  });

  it("is read-only without the update permission", async () => {
    show({ canUpdate: false });
    await loaded();

    expect(mfa().disabled).toBe(true);
    expect(selfRegistration().disabled).toBe(true);
    expect(days().disabled).toBe(true);
    expect(passwordLength().disabled).toBe(true);
    expect(history().disabled).toBe(true);
    expect(lifetime().disabled).toBe(true);
    expect(screen.queryByRole("button", { name: "Save changes" })).toBeNull();
    expect(screen.getByText("You can view these settings but not change them.")).toBeDefined();
  });

  it("does not offer password expiry for the Platform Organization [AS=AS-USR-44]", async () => {
    show({ isPlatform: true });
    await loaded();

    expect(screen.queryByRole("spinbutton", { name: "Password expiry (days)" })).toBeNull();
  });

  it("does not offer self-registration for the Platform Organization", async () => {
    show({ isPlatform: true });
    await loaded();

    expect(screen.queryByRole("checkbox", { name: /create their own account/i })).toBeNull();
    expect(screen.getAllByRole("checkbox")).toHaveLength(1);
  });

  it("shows what the server refused, with the error reference", async () => {
    server.use(
      http.put("*/bff/api/organizations/t-1/settings", () =>
        HttpResponse.json(
          { status: 422, code: "settings.invalid", title: "The settings are invalid or weaker than the platform policy.", correlationId: "corr-422", errors: [{ field: "mfa.required", code: "settings.below_platform_ceiling", message: "Below the platform policy." }] },
          { status: 422 },
        ),
      ),
    );
    const user = userEvent.setup();
    show();
    await loaded();

    await user.click(mfa());
    await user.click(save());

    const alert = await screen.findByRole("alert");
    expect(alert.textContent).toContain("weaker than the platform policy");
    expect(alert.textContent).toContain("Below the platform policy.");
    expect(alert.textContent).toContain("corr-422");
    expect(mfa().checked).toBe(true); // what was typed is not lost
  });

  it("refreshes the session and retries once on csrf.invalid", async () => {
    server.use(http.put("*/bff/api/organizations/t-1/settings", () => HttpResponse.json({ status: 403, code: "csrf.invalid" }, { status: 403 }), { once: true }));
    const refreshSession = vi.fn(async () => undefined);
    const user = userEvent.setup();
    show({ refreshSession });
    await loaded();

    await user.click(mfa());
    await user.click(save());

    expect(await screen.findByText("Settings saved.")).toBeDefined();
    expect(refreshSession).toHaveBeenCalledTimes(1);
  });
});

describe("concurrent edit [FR=FR-CON-005] [AS=AS-CON-06]", () => {
  async function conflict() {
    const user = userEvent.setup();
    const view = show();
    await loaded();
    // Someone else changes the lifetime and an unoffered value after this screen read them.
    stored = { ...document(), password: { minLength: 20 }, registration: { ...document().registration, invitationLifetimeDays: 2 } };
    version = 9;
    await user.click(mfa());
    await user.click(save());
    return { user, view, dialog: await screen.findByRole("alertdialog") };
  }

  it("shows a dialog with the error reference and saves nothing", async () => {
    const { dialog } = await conflict();

    expect(dialog.textContent).toContain("corr-409");
    expect(stored.mfa.required).toBe(false);
  });

  it("can merge: keeps my change on top of the newer settings, for me to review and save", async () => {
    const { user, dialog } = await conflict();

    await user.click(within(dialog).getByRole("button", { name: "Keep my changes" }));

    await waitFor(() => expect(screen.queryByRole("alertdialog")).toBeNull());
    expect(mfa().checked).toBe(true);
    expect(days().value).toBe("2");
    expect(puts).toHaveLength(1); // merging does not save by itself

    await user.click(save());

    expect(await screen.findByText("Settings saved.")).toBeDefined();
    expect(puts[1]).toEqual({
      ifMatch: '"9"',
      csrf: "tok",
      body: { ...document(), mfa: { required: true }, password: { minLength: 20 }, registration: { ...document().registration, invitationLifetimeDays: 2 } },
    });
  });

  it("can reload: drops my change and shows the newer settings", async () => {
    const { user, dialog } = await conflict();

    await user.click(within(dialog).getByRole("button", { name: "Discard my changes" }));

    await waitFor(() => expect(screen.queryByRole("alertdialog")).toBeNull());
    expect(mfa().checked).toBe(false);
    expect(days().value).toBe("2");
    expect(save().disabled).toBe(true);
  });
});

describe("organization settings in the console [FR=FR-CON-002] [AS=AS-CON-11]", () => {
  function signedIn(permissions: string[]) {
    server.use(
      http.get("*/bff/user", () => HttpResponse.json({ authenticated: true, displayName: "Tia Tenant", organization: "t-1", csrfToken: "tok" })),
      http.get("*/bff/api/me/capabilities", () => HttpResponse.json({ platform: [], organizations: [{ organizationId: "t-1", roles: [], permissions }] })),
      http.get("*/bff/api/organizations/t-1", () => HttpResponse.json({ id: "t-1", name: "Acme" })),
    );
  }

  it("is in the menu for someone who may read settings, and has no WCAG violation", async () => {
    signedIn(["organization.settings.read", "organization.settings.update"]);
    window.location.hash = "#settings";

    const { container } = render(<App />);
    await loaded();

    expect(screen.getByRole("link", { name: "Settings" })).toBeDefined();
    expect(mfa().disabled).toBe(false);
    const results = await axe.run(container, { runOnly: { type: "tag", values: ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"] } });
    expect(results.violations.map((v) => v.id)).toEqual([]);
  });

  it("is read-only in the menu for someone who may only read", async () => {
    signedIn(["organization.settings.read"]);

    render(<App />);
    await loaded();

    expect(mfa().disabled).toBe(true);
  });
});
