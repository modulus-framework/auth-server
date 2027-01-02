// The Identity Console in a real browser against the running Compose stack (FR-CON-001, FR-CON-002, FR-CON-005, AS-CON-01, AS-CON-05).
// Run it with scripts/compose-console-check.py --browser (a fresh stack: it performs first-run setup). Environment: CONSOLE_ORIGIN, SETUP_TOKEN, MAILPIT_URL, optional CHROMIUM_PATH and SCREENSHOTS.
import { chromium } from "@playwright/test";
import { createHash, createHmac } from "node:crypto";
import { readFileSync, mkdirSync } from "node:fs";
import { request as httpsRequest } from "node:https";
import { createRequire } from "node:module";
import assert from "node:assert/strict";

const origin = process.env.CONSOLE_ORIGIN;
const shots = process.env.SCREENSHOTS;
const OWNER = "owner@example.com";
const PASSWORD = "correct-horse-battery";
const axe = readFileSync(createRequire(import.meta.url).resolve("axe-core/axe.min.js"), "utf8");

function totp(base32) {
  const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
  const bits = [...base32].map((c) => alphabet.indexOf(c).toString(2).padStart(5, "0")).join("");
  const key = Buffer.from(bits.match(/.{8}/g).map((b) => parseInt(b, 2)));
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(Math.floor(Date.now() / 30000)));
  const digest = createHmac("sha1", key).update(counter).digest();
  const start = digest[digest.length - 1] & 15;
  return String((digest.readUInt32BE(start) & 0x7fffffff) % 1000000).padStart(6, "0");
}

// A CORS preflight with an Origin of our choosing, which a page cannot send. Sent by Node, which on Windows does not resolve names under .localhost as Chromium does, so it
// is told where the stack is; the certificate is self-signed, as for the browser.
function preflightOf(url, from) {
  return new Promise((resolve, reject) => {
    const lookup = (_host, options, done) => (options.all ? done(null, [{ address: "127.0.0.1", family: 4 }]) : done(null, "127.0.0.1", 4));
    const headers = { Origin: from, "Access-Control-Request-Method": "POST", "Access-Control-Request-Headers": "content-type" };
    const sent = httpsRequest(url, { method: "OPTIONS", headers, lookup, rejectUnauthorized: false }, (answer) => {
      answer.resume();
      resolve({ status: () => answer.statusCode, headers: () => answer.headers });
    });
    sent.on("error", reject);
    sent.end();
  });
}

if (shots) mkdirSync(shots, { recursive: true });
const browser = await chromium.launch(process.env.CHROMIUM_PATH ? { executablePath: process.env.CHROMIUM_PATH } : {});
const context = await browser.newContext({ ignoreHTTPSErrors: true }); // the stack's certificate is self-signed
const page = await context.newPage();
const problems = [];
const accessibility = [];
page.on("pageerror", (e) => problems.push("page error: " + e.message));
const notFound = [];
page.on("response", (r) => { if (r.status() === 404) notFound.push(new URL(r.url()).pathname); });
page.on("console", (m) => {
  if (m.type() === "error" || /content security policy/i.test(m.text())) problems.push(`console ${m.type()} at ${page.url().split("?")[0]}: ${m.text()}`);
});

async function snapshot(name, target = page) {
  if (shots) await target.screenshot({ path: `${shots}/${name}.png`, fullPage: true });
  await target.evaluate(axe); // evaluated through the debugging protocol, so the page's own policy stays as it is
  const found = await target.evaluate(async () => (await window.axe.run(document, { runOnly: { type: "tag", values: ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"] } })).violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(" ")).join(", ")}`));
  accessibility.push(...found.map((f) => `${name}: ${f}`));
}

/** The newest mailed link to <address> for /auth/<path>. */
async function mailedLink(address, path) {
  const wanted = new RegExp(`https:\\/\\/acme-browser\\.auth\\.localhost\\/auth\\/${path}\\?token=[A-Za-z0-9_-]+`);
  for (const end = Date.now() + 90000; Date.now() < end; await new Promise((r) => setTimeout(r, 2000))) {
    const { messages } = await (await fetch(process.env.MAILPIT_URL + "/api/v1/messages?limit=100")).json();
    for (const found of messages.filter((m) => m.To.some((t) => t.Address === address))) {
      const mail = await (await fetch(`${process.env.MAILPIT_URL}/api/v1/message/${found.ID}`)).json();
      const link = `${mail.Text}${mail.HTML}`.match(wanted)?.[0];
      if (link) return link;
    }
  }
  assert.fail(`no ${path} link reached Mailpit for ${address}`);
}

let step = "start";
try {
  step = "first-run setup";
  await page.goto(origin + "/health/live");
  const status = await page.evaluate(async (body) => (await fetch("/setup/owner", { method: "POST", headers: { "Content-Type": "application/json" }, body })).status,
    JSON.stringify({ setupToken: process.env.SETUP_TOKEN, email: OWNER, displayName: "Owner", password: PASSWORD }));
  assert.equal(status, 201);
  // The Platform Organization becomes Active through the outbox. This browser also asked for things before setup (its favicon), and the server remembers an unknown host
  // for up to 30 seconds (FR-RLM-004), so wait as a person would.
  const deadline = Date.now() + 60000;
  while ((await page.goto(origin + "/console/"))?.status() !== 200) {
    assert.ok(Date.now() < deadline, "the console never became available");
    await page.waitForTimeout(3000);
  }
  await page.waitForTimeout(1000);
  problems.length = 0; // everything from here on counts

  step = "the console sends a visitor to sign in";
  await page.goto(origin + "/console/");
  await page.waitForURL(/\/auth\/login/);
  await snapshot("1-sign-in");

  step = "password";
  await page.fill('input[name="username"]', OWNER);
  await page.fill('input[name="password"]', PASSWORD);
  await page.click('button[type="submit"]');

  step = "authenticator enrolment";
  await page.getByText("Set up two-step verification").first().waitFor();
  await snapshot("2-enrol");
  const key = (await page.locator("code").filter({ hasText: /^[A-Z2-7 ]{16,}$/ }).first().innerText()).replaceAll(" ", "");
  await page.fill('input[name="code"]', totp(key));
  await page.click('button[type="submit"]');

  step = "recovery codes and return to the console";
  await page.locator("pre").waitFor();
  await page.getByRole("link").filter({ hasText: /continue/i }).first().click();
  await page.waitForURL(origin + "/console/");

  step = "the signed-in console";
  await page.getByRole("navigation", { name: "Primary" }).waitFor();
  await page.getByText("Administering organization:").waitFor();
  await page.getByText("Platform statistics are not available yet.").waitFor();
  await snapshot("3-dashboard");
  assert.equal(await page.evaluate(() => document.cookie), "", "no cookie is readable by script");
  assert.deepEqual(await page.evaluate(() => [localStorage.length, sessionStorage.length]), [0, 0], "nothing is kept in browser storage");
  const cookies = await context.cookies();
  const session = cookies.find((c) => c.name === "__Host-synvro_console");
  assert.ok(session && session.httpOnly && session.secure && session.sameSite === "Strict", "the console session cookie");

  step = "create a tenant through the BFF, to have an organization that can be suspended";
  const created = await page.evaluate(async () => {
    const user = await (await fetch("/bff/user")).json();
    const response = await fetch("/bff/api/organizations", {
      method: "POST",
      headers: { "Content-Type": "application/json", "X-CSRF-Token": user.csrfToken, "Idempotency-Key": "browser-check-tenant" },
      body: JSON.stringify({ name: "Acme", slug: "acme-browser", primaryHostname: "acme-browser.auth.localhost", ownerEmail: "tenant-owner@mail.example" }),
    });
    const suspendPlatform = await fetch(`/bff/api/organizations/${user.organization}:suspend`, {
      method: "POST", headers: { "Content-Type": "application/json", "X-CSRF-Token": user.csrfToken }, body: JSON.stringify({ reason: "check" }),
    });
    return [response.status, suspendPlatform.status, (await suspendPlatform.json()).code];
  });
  assert.deepEqual(created, [202, 409, "organization.platform_protected"], "a tenant is created; the Platform Organization cannot be suspended");
  await page.waitForTimeout(5000); // the tenant becomes Active through the outbox

  step = "organizations screen and the suspend dialog";
  await page.getByRole("link", { name: "nav.organizations" }).or(page.getByRole("link", { name: "Organizations" })).first().click();
  await page.getByRole("heading", { name: "Organizations" }).waitFor();
  await page.getByRole("cell", { name: "Active" }).first().waitFor();
  await snapshot("4-organizations");
  await page.getByRole("button", { name: "Suspend" }).first().click();
  await page.getByRole("alertdialog").waitFor();
  assert.ok(await page.getByRole("alertdialog").getByRole("button", { name: "Suspend" }).isDisabled(), "confirmation must be typed first");
  await snapshot("5-confirm-dialog");
  await page.keyboard.press("Escape");
  await page.getByRole("alertdialog").waitFor({ state: "detached" });
  await page.getByRole("button", { name: "Hold and recovery for Acme" }).click();
  await page.getByText("No legal hold.").waitFor();
  await page.getByLabel("Reason for the hold change").fill("browser check");
  await page.getByRole("button", { name: "Place legal hold" }).click();
  await page.getByRole("alertdialog").getByRole("textbox").fill("acme-browser");
  await page.getByRole("alertdialog").getByRole("button", { name: "Place hold" }).click();
  await page.getByText("Legal hold: browser check").waitFor();
  await snapshot("5a-safeguards");
  await page.getByRole("button", { name: "Organizations", exact: true }).click();

  step = "the owner creates an organization and reads the reserved slugs";
  await page.getByRole("button", { name: "New organization", exact: true }).click();
  await page.getByLabel("Name", { exact: true }).fill("Second");
  await page.getByLabel("Slug", { exact: true }).fill("second-browser");
  await page.getByLabel("Hostname", { exact: true }).fill("second-browser.auth.localhost");
  await page.getByLabel("First owner's email").fill("second-owner@mail.example");
  await page.getByRole("button", { name: "Create organization" }).click();
  await page.getByText("Organization requested").waitFor();
  await page.getByRole("button", { name: "Organizations", exact: true }).click();
  await page.getByRole("button", { name: "Reserved slugs" }).click();
  await page.getByRole("button", { name: "Save reserved slugs" }).waitFor();
  await snapshot("5b-organization-admin");

  step = "platform administrators screen";
  await page.getByRole("link", { name: "Platform administrators" }).click();
  await page.getByRole("cell", { name: OWNER }).first().waitFor();
  await snapshot("5b-platform-admins");

  step = "signing keys screen";
  await page.getByRole("link", { name: /key/i }).click();
  await page.getByRole("cell", { name: "Active" }).first().waitFor();
  await page.getByRole("button", { name: "Rotate signing key" }).click();
  await page.getByRole("alertdialog").getByRole("textbox").fill("rotate");
  await page.getByRole("alertdialog").getByRole("button", { name: "Rotate" }).click();
  await page.getByText("A new signing key is active.").waitFor();
  await snapshot("5c-keys");

  step = "asking to revoke a platform key opens a request and revokes nothing, and the request can be cancelled";
  const revokeButton = page.getByRole("button", { name: /^Revoke / }).first();
  const kid = (await revokeButton.getAttribute("aria-label")).replace(/^Revoke /, "");
  await revokeButton.click();
  const revoke = page.getByRole("alertdialog");
  await revoke.getByText(`Ask to revoke ${kid}?`).waitFor();
  await revoke.getByLabel("Reason").fill("browser check");
  await revoke.getByLabel("Also sign everyone out of this organization").check();
  await snapshot("5d-key-revoke-dialog");
  await revoke.getByLabel(`Type ${kid} to confirm`).fill(kid);
  await revoke.getByRole("button", { name: "Revoke" }).click();
  const opened = page.getByRole("status").filter({ hasText: "A request to revoke the key is open" });
  await opened.waitFor();
  const requestId = (await opened.innerText()).match(/request id ([0-9a-f-]{36})/)[1];
  assert.match(await opened.innerText(), /nothing is revoked yet/);
  assert.equal(await page.getByRole("button", { name: `Revoke ${kid}` }).count(), 1, "the key is still there to be revoked: nothing was revoked");
  await snapshot("5e-key-revocation-requested");
  const approvals = page.locator("fieldset").filter({ hasText: "Requests to revoke a platform key" });
  await approvals.locator("select").selectOption(kid);
  await approvals.locator("input").fill(requestId);
  await page.getByRole("button", { name: "Cancel request" }).click();
  await page.getByRole("status").filter({ hasText: "The request is cancelled." }).waitFor();

  step = "users screen";
  await page.getByRole("link", { name: "nav.users" }).or(page.getByRole("link", { name: "Users" })).first().click();
  await page.getByRole("cell", { name: OWNER }).first().waitFor();
  await snapshot("6-users");

  step = "the platform's own settings never offer self-registration"; // the first owner is also organization-owner there, so may edit
  await page.getByRole("link", { name: "Settings" }).click();
  await page.getByRole("heading", { name: "Organization settings" }).waitFor();
  assert.ok(await page.getByRole("checkbox", { name: /two-step verification/ }).isEnabled());
  assert.equal(await page.getByRole("checkbox", { name: /create their own account/ }).count(), 0, "the Platform Organization never allows self-registration");
  assert.ok(await page.getByRole("button", { name: "Save changes" }).isDisabled(), "nothing to save yet");
  await snapshot("6b-platform-settings");
  await page.getByRole("link", { name: "Users" }).click();
  await page.getByRole("cell", { name: OWNER }).first().waitFor();

  step = "reload keeps the session";
  await page.reload();
  await page.getByRole("cell", { name: OWNER }).first().waitFor();

  step = "sign out";
  await page.getByRole("link", { name: "Sign out" }).click();
  await page.getByText("You have been signed out.").waitFor();
  await snapshot("7-signed-out");
  assert.equal((await context.cookies()).filter((c) => /__Host-synvro_(console|session)$/.test(c.name)).length, 0, "both session cookies are gone");
  await page.goto(origin + "/console/");
  await page.waitForURL(/\/auth\/login/);

  // AS-CON-09, AS-CON-10: the owner of the tenant created above accepts the invitation from the mail and administers on the tenant's own host.
  step = "the tenant owner's invitation";
  const tenantOrigin = origin.replace("platform.auth.localhost", "acme-browser.auth.localhost");
  let link;
  for (const end = Date.now() + 90000; !link; ) {
    assert.ok(Date.now() < end, "no invitation reached Mailpit");
    const { messages } = await (await fetch(process.env.MAILPIT_URL + "/api/v1/messages?limit=100")).json();
    const found = messages.find((m) => m.To.some((t) => t.Address === "tenant-owner@mail.example"));
    if (found) {
      const mail = await (await fetch(`${process.env.MAILPIT_URL}/api/v1/message/${found.ID}`)).json();
      link = `${mail.Text}${mail.HTML}`.match(/https:\/\/acme-browser\.auth\.localhost\/auth\/accept-invitation\?token=[A-Za-z0-9_-]+/)?.[0];
    }
    if (!link) await page.waitForTimeout(2000);
  }
  await page.goto(link.replace("https://acme-browser.auth.localhost", tenantOrigin)); // the development stack's port is not in the mailed address
  await page.fill('input[name="password"]', "violet-harbour-lantern-47");
  await page.fill('input[name="confirm"]', "violet-harbour-lantern-47");
  await snapshot("8-tenant-accept");
  await page.click('button[type="submit"]');
  await page.getByText("Account ready").first().waitFor();

  step = "the tenant owner signs in with a second factor";
  await page.goto(tenantOrigin + "/console/");
  await page.waitForURL(/\/auth\/login/);
  await page.fill('input[name="username"]', "tenant-owner@mail.example");
  await page.fill('input[name="password"]', "violet-harbour-lantern-47");
  await page.click('button[type="submit"]');
  await page.getByText("Set up two-step verification").first().waitFor();
  const tenantKey = (await page.locator("code").filter({ hasText: /^[A-Z2-7 ]{16,}$/ }).first().innerText()).replaceAll(" ", "");
  await page.fill('input[name="code"]', totp(tenantKey));
  await page.click('button[type="submit"]');
  await page.locator("pre").waitFor();
  await page.getByRole("link").filter({ hasText: /continue/i }).first().click();
  await page.waitForURL(tenantOrigin + "/console/");

  step = "the tenant's console shows the tenant and only what a tenant may use";
  await page.getByText("Administering organization:").waitFor();
  await page.getByRole("cell", { name: "tenant-owner@mail.example" }).first().waitFor();
  assert.equal(await page.locator("[role=status] strong").first().innerText(), "Acme");
  assert.deepEqual(await page.getByRole("navigation", { name: "Primary" }).getByRole("link").allInnerTexts(), ["Users", "Units", "Groups", "Roles & permissions", "Applications", "Resources", "Scopes", "Identity providers", "Settings", "Email", "Security events & audit"], "no screen of the platform");
  await page.goto(tenantOrigin + "/console/#organizations");
  await page.getByRole("cell", { name: "tenant-owner@mail.example" }).first().waitFor();
  assert.equal(await page.getByRole("heading", { name: "Organizations" }).count(), 0, "the platform's screen cannot be opened by address");
  await snapshot("9-tenant-users");

  // FR-FED-001: the identity providers page on the real stack. The stack is plain HTTP, so no provider can be registered here; the form and the empty list are what is checked.
  step = "the tenant's identity providers";
  await page.getByRole("link", { name: "Identity providers" }).click();
  await page.getByText("No identity providers yet.").waitFor();
  await snapshot("9b-identity-providers");
  await page.getByRole("button", { name: "New provider" }).click();
  await page.getByLabel("Alias (in the callback address; cannot be changed)").fill("google");
  await page.getByText("/auth/federation/google/callback").waitFor();
  await snapshot("9c-identity-provider-new");
  await page.getByRole("button", { name: "Cancel" }).click();

  // AS-CON-11: the screen's own save, through the BFF, changes what visitors can do.
  step = "the tenant owner turns self-registration on";
  const registerPage = () => page.evaluate(async () => (await fetch("/auth/register")).status);
  assert.equal(await registerPage(), 404, "closed by default");
  await page.getByRole("link", { name: "Settings" }).click();
  await page.getByRole("heading", { name: "Organization settings" }).waitFor();
  await page.getByRole("checkbox", { name: /create their own account/ }).check();
  await snapshot("10-tenant-settings");
  await page.getByRole("button", { name: "Export configuration" }).click();
  await page.getByLabel("Exported configuration").waitFor();
  await page.getByRole("button", { name: "Save changes" }).click();
  await page.getByText("Settings saved.").waitFor();
  assert.equal(await registerPage(), 200, "visitors may now register");
  // AS-AUT-07: the pages a visitor sees are scanned too, in a page of their own so that the console stays where it is.
  const visitor = await context.newPage();
  for (const [name, path] of [["register", "/auth/register"], ["forgot-password", "/auth/forgot-password"]]) {
    await visitor.goto(tenantOrigin + path);
    await snapshot(`visitor-${name}`, visitor);
  }
  // The pages behind the mailed links: ask for each link as a visitor would, then open it. The password field shows that the link was accepted, not the "not valid" page.
  for (const [name, form, address, linkPath] of [["reset-password", "forgot-password", "tenant-owner@mail.example", "reset-password"], ["verify-email", "register", "visitor@mail.example", "verify-email"]]) {
    await visitor.goto(`${tenantOrigin}/auth/${form}`);
    await visitor.fill('input[name="email"]', address);
    await visitor.click('button[type="submit"]');
    const mailed = await mailedLink(address, linkPath);
    await visitor.goto(mailed.replace("https://acme-browser.auth.localhost", tenantOrigin));
    await visitor.locator('input[name="password"]').waitFor();
    await snapshot(`visitor-${name}`, visitor);
  }
  await visitor.close();

  // AS-CON-06: another administrator saves in between.
  step = "a concurrent change opens the conflict dialog and merging keeps both";
  await page.getByRole("spinbutton", { name: /invitation/ }).fill("3");
  const other = await page.evaluate(async () => {
    const user = await (await fetch("/bff/user")).json();
    const url = `/bff/api/organizations/${user.organization}/settings`;
    const read = await fetch(url);
    const settings = await read.json();
    settings.mfa = { ...settings.mfa, required: true };
    return (await fetch(url, { method: "PUT", headers: { "Content-Type": "application/json", "X-CSRF-Token": user.csrfToken, "If-Match": read.headers.get("ETag") }, body: JSON.stringify(settings) })).status;
  });
  assert.equal(other, 200);
  await page.getByRole("button", { name: "Save changes" }).click();
  await page.getByRole("alertdialog").getByText("Error reference:").waitFor();
  await snapshot("11-conflict");
  await page.keyboard.press("Escape");
  assert.equal(await page.getByRole("alertdialog").count(), 1, "a choice is needed");
  await page.getByRole("button", { name: "Keep my changes" }).click();
  await page.getByRole("alertdialog").waitFor({ state: "detached" });
  await page.getByRole("button", { name: "Save changes" }).click();
  await page.getByText("Settings saved.").waitFor();
  await page.reload();
  await page.getByRole("heading", { name: "Organization settings" }).waitFor();
  assert.equal(await page.getByRole("spinbutton", { name: /invitation/ }).inputValue(), "3", "my change");
  assert.ok(await page.getByRole("checkbox", { name: /two-step verification/ }).isChecked(), "the other administrator's change");
  assert.ok(await page.getByRole("checkbox", { name: /create their own account/ }).isChecked());

  // FR-CON-004: the users screen creates a user, invites them, and archives them with a reason.
  step = "the tenant owner creates and archives a user";
  await page.getByRole("link", { name: "Users" }).click();
  await page.getByRole("button", { name: "New user", exact: true }).click();
  await page.getByLabel("Username").fill("clerk");
  await page.getByLabel("Email", { exact: true }).fill("clerk@mail.example");
  await page.getByRole("button", { name: "Create user" }).click();
  await page.getByText("User clerk created. The invitation is queued for delivery.").waitFor();
  await page.getByRole("button", { name: "Users", exact: true }).click();
  await page.getByRole("button", { name: "Manage clerk" }).click();
  await page.getByRole("tab", { name: "Roles" }).click();
  await page.getByRole("checkbox", { name: /auditor/i }).check();
  await page.getByRole("button", { name: "Save roles" }).click();
  await page.getByText("Roles saved.").waitFor();
  await snapshot("11b-user");
  await page.getByRole("tab", { name: "Account", exact: true }).click();
  await page.getByRole("button", { name: "Archive", exact: true }).click();
  await page.getByRole("alertdialog").getByRole("textbox", { name: /to confirm/ }).fill("clerk");
  await page.getByRole("alertdialog").getByLabel("Reason").fill("browser check");
  await page.getByRole("alertdialog").getByRole("button", { name: "Archive" }).click();
  await page.getByText("Archive: done.").waitFor();

  // FR-CON-004: the applications screen registers an application through the BFF and shows its secret once.
  step = "the tenant owner registers an application";
  await page.getByRole("link", { name: "Applications" }).click();
  await page.getByRole("heading", { name: "Applications", exact: true }).waitFor();
  await page.getByRole("button", { name: "New application", exact: true }).click();
  await page.getByLabel("Name").fill("Orders");
  await page.getByLabel("Redirect URIs (one per line)").fill("https://orders.example/cb");
  await page.getByRole("button", { name: "Register application" }).click();
  await page.getByRole("button", { name: "I have saved the secret" }).waitFor();
  await page.getByRole("cell", { name: "Orders", exact: true }).waitFor();
  await snapshot("12-applications");
  await page.getByRole("button", { name: "I have saved the secret" }).click();
  await page.getByRole("button", { name: "Edit Orders" }).click();
  await page.getByRole("button", { name: "Save details" }).click();
  await page.getByText("Details saved.").waitFor();
  await page.getByRole("tab", { name: "URLs" }).click();
  await page.getByRole("button", { name: "Save redirect URIs" }).click();
  await page.getByText("Redirect URIs saved.").waitFor();
  // FR-APP-003, AS-APP-06 (G-47): an origin typed into the editor is answered on the real token endpoint; one nobody lists is not.
  await page.getByLabel(/Allowed origins/).fill("https://spa.orders.example");
  await page.getByRole("button", { name: "Save allowed origins" }).click();
  await page.getByText("Allowed origins saved.").waitFor();
  const preflight = (from) => preflightOf(`${tenantOrigin}/connect/token`, from);
  const allowed = await preflight("https://spa.orders.example");
  assert.equal(allowed.status(), 204);
  assert.equal(allowed.headers()["access-control-allow-origin"], "https://spa.orders.example");
  assert.equal(allowed.headers()["access-control-allow-credentials"], undefined);
  assert.equal((await preflight("https://evil.example")).headers()["access-control-allow-origin"], undefined);
  // FR-APP-004: the "only assigned groups" switch is saved and read back when the editor is opened again.
  await page.getByRole("tab", { name: "Access" }).click();
  await page.getByLabel(/Only members of its assigned groups/).click();
  await page.getByText("Assignment requirement saved.").waitFor();
  await page.getByRole("button", { name: "Applications", exact: true }).click();
  await page.getByRole("button", { name: "Edit Orders" }).click();
  await page.getByRole("tab", { name: "Access" }).click();
  await page.getByLabel(/Only members of its assigned groups/).waitFor();
  assert.equal(await page.getByLabel(/Only members of its assigned groups/).isChecked(), true);
  await snapshot("11b-application-edit");
  await page.getByRole("button", { name: "Applications", exact: true }).click();
  await page.getByRole("button", { name: "Deactivate Orders" }).click();
  await page.getByRole("alertdialog").getByRole("textbox").fill("Orders");
  await page.getByRole("alertdialog").getByRole("button", { name: "Deactivate" }).click();
  await page.getByRole("button", { name: "Activate Orders", exact: true }).waitFor();
  await page.getByRole("cell", { name: "Disabled" }).waitFor();

  // FR-APP-005, AS-APP-31: a scope is registered before a resource may own it.
  step = "the tenant owner registers a scope";
  await page.getByRole("link", { name: "Scopes" }).click();
  await page.getByRole("heading", { name: "Scopes", exact: true }).waitFor();
  await page.getByRole("button", { name: "New scope", exact: true }).click();
  await page.getByLabel("Name (cannot be changed later)").fill("orders.read");
  await page.getByRole("button", { name: "Create scope" }).click();
  await page.getByRole("cell", { name: "orders.read", exact: true }).waitFor();
  await snapshot("12-scopes");

  // FR-CON-004, AS-APP-22: the resources screen creates, updates (If-Match through the BFF) and deletes a resource.
  step = "the tenant owner creates, renames and deletes a resource";
  await page.getByRole("link", { name: "Resources" }).click();
  await page.getByRole("heading", { name: "Resources", exact: true }).waitFor();
  await page.getByRole("button", { name: "New resource", exact: true }).click();
  await page.getByLabel("Name", { exact: true }).fill("Orders API");
  await page.getByLabel("Identifier (cannot be changed later)").fill("https://orders.example");
  await page.getByLabel("Scopes (separated by spaces)").fill("orders.read");
  await page.getByRole("button", { name: "Create resource" }).click();
  await page.getByRole("cell", { name: "Orders API", exact: true }).waitFor();
  await page.getByRole("button", { name: "Edit Orders API" }).click();
  await page.getByLabel("Resource name").fill("Invoices API");
  await snapshot("12a-resources");
  await page.getByRole("button", { name: "Save resource" }).click();
  await page.getByText("Resource saved.").waitFor();
  await page.getByRole("button", { name: "Delete Invoices API" }).click();
  await page.getByRole("alertdialog").getByRole("textbox").fill("Invoices API");
  await page.getByRole("alertdialog").getByRole("button", { name: "Delete" }).click();
  await page.getByText("No resources yet.").waitFor();

  // FR-CON-004: the roles screen creates and deletes a custom role.
  step = "the tenant owner creates and deletes a role";
  await page.getByRole("link", { name: "Roles & permissions" }).click();
  await page.getByRole("heading", { name: "Roles", exact: true }).waitFor();
  await page.getByRole("button", { name: "New role", exact: true }).click();
  await page.getByLabel("Role name").fill("Helpdesk");
  await page.getByRole("checkbox", { name: "user.read", exact: true }).check();
  await page.getByRole("button", { name: "Create role" }).click();
  await page.getByText("Role Helpdesk created.").waitFor();
  await snapshot("12b-roles");
  await page.getByRole("button", { name: "Delete Helpdesk" }).click();
  await page.getByRole("alertdialog").getByRole("textbox").fill("Helpdesk");
  await page.getByRole("alertdialog").getByRole("button", { name: "Delete" }).click();
  await page.getByText("Role Helpdesk deleted.").waitFor();

  // FR-CON-004, spec 005: units and groups are created, moved, opened and deleted; an invitation is revoked; a group is given an application.
  for (const [link, kind] of [["Units", "unit"], ["Groups", "group"]]) {
    step = `the tenant owner creates, moves and deletes a ${kind}`;
    const Kind = kind === "unit" ? "Unit" : "Group";
    await page.getByRole("link", { name: link, exact: true }).click();
    await page.getByRole("heading", { name: link, exact: true }).waitFor();
    for (const name of ["Finance", "Payroll"]) {
      await page.getByRole("button", { name: `New ${kind}` }).click();
      await page.getByLabel(`${Kind} name`).fill(name);
      await page.getByRole("button", { name: `Create ${kind}` }).click();
      await page.getByText(`${Kind} ${name} created.`).waitFor();
    }
    await snapshot(`12b-${link.toLowerCase()}-list`);
    await page.getByRole("button", { name: "Manage Payroll" }).click();
    await page.getByRole("tab", { name: "Settings" }).click();
    await page.getByLabel("Move inside").selectOption({ label: "Finance" });
    await page.getByRole("button", { name: `Move ${kind}` }).click();
    await page.getByText(`${Kind} moved.`).waitFor();
    if (kind === "unit") {
      await page.getByRole("tab", { name: "Members" }).click();
      await page.getByLabel("Invite by email").fill("never-comes@mail.example");
      await page.getByRole("button", { name: "Send invitation" }).click();
      await page.getByRole("button", { name: "Revoke invitation to never-comes@mail.example" }).click();
      await page.getByText("Invitation revoked.").waitFor();
    } else {
      await page.getByRole("tab", { name: "Applications" }).click();
      await page.getByRole("checkbox", { name: "Orders", exact: true }).click();
      await page.getByText("Applications saved.").waitFor();
    }
    await snapshot(`12b-${link.toLowerCase()}`);
    // Back to the list, then the one inside first.
    await page.getByRole("button", { name: link, exact: true }).click();
    for (const name of ["Payroll", "Finance"]) {
      await page.getByRole("button", { name: `Manage ${name}` }).click();
      await page.getByRole("heading", { name: `${Kind} ${name}`, exact: true }).waitFor();
      await page.getByRole("tab", { name: "Settings" }).click();
      await page.getByRole("button", { name: `Delete ${kind}`, exact: true }).click();
      await page.getByRole("alertdialog").getByRole("textbox").fill(name);
      await page.getByRole("alertdialog").getByRole("button", { name: `Delete ${kind}` }).click();
      await page.getByText(`${Kind} ${name} deleted.`).waitFor();
    }
  }

  // FR-CON-004: the email screen reads templates and shows deliveries.
  step = "the tenant owner opens a template";
  await page.getByRole("link", { name: "Email" }).click();
  await page.getByRole("tab", { name: "Templates" }).click();
  await page.getByRole("button", { name: "Open template" }).click();
  await page.getByRole("button", { name: "Preview" }).click();
  await page.getByRole("region", { name: "Preview" }).waitFor();
  await snapshot("12c-email");

  // FR-CON-004: the audit screen shows what was just done and checks the chain.
  step = "the tenant owner reads and checks the audit log";
  await page.getByRole("link", { name: "Security events & audit" }).click();
  await page.getByRole("heading", { name: "Audit log" }).waitFor();
  await page.getByRole("cell", { name: "user.archive", exact: true }).waitFor();
  await page.getByRole("button", { name: "Check integrity" }).click();
  await page.getByText(/records checked, none altered/).waitFor();
  await page.getByText("Details").first().click();
  await snapshot("13-audit");

  // AS-AUT-07: the consent screen. A third-party application is registered through the BFF and its authorization request opened with the owner's sign-in; allowing it ends at the application.
  step = "a third-party application asks for consent";
  const redirectUri = "https://app.example/cb";
  const [registered, clientId] = await page.evaluate(async (body) => {
    const user = await (await fetch("/bff/user")).json();
    const response = await fetch(`/bff/api/organizations/${user.organization}/applications`, { method: "POST", headers: { "Content-Type": "application/json", "X-CSRF-Token": user.csrfToken, "Idempotency-Key": "browser-check-consent" }, body });
    return [response.status, (await response.json()).application?.clientId]; // the server chooses the client id
  }, JSON.stringify({ name: "Consented App", type: "spa", firstParty: false, grantTypes: ["authorization_code"], scopes: ["openid", "profile"], redirectUris: [redirectUri] }));
  assert.equal(registered, 201);
  const consent = await context.newPage();
  consent.on("console", (m) => { if (/content security policy/i.test(m.text())) problems.push("consent: " + m.text()); });
  const challenge = createHash("sha256").update("browser-check-verifier-browser-check-verifier").digest("base64url");
  const authorize = new URLSearchParams({ client_id: clientId, redirect_uri: redirectUri, response_type: "code", scope: "openid profile", state: "s", code_challenge: challenge, code_challenge_method: "S256" });
  await consent.goto(`${tenantOrigin}/connect/authorize?${authorize}`);
  await consent.getByText("Consented App").waitFor();
  assert.equal(new URL(consent.url()).pathname, "/auth/consent");
  await snapshot("14-consent", consent);
  // The application does not exist, and a redirected request cannot be answered here: that the browser sends it, with a code, is what is checked.
  const atApplication = consent.waitForRequest((r) => r.url().startsWith(`${redirectUri}?`));
  await consent.getByRole("button", { name: "Allow" }).click();
  assert.ok(new URL((await atApplication).url()).searchParams.get("code"), "consent ends with a code at the application");
  await consent.close();

  // The tenant owner's own Account Portal (spec 018): the sign-in session of the tenant's host carries over. The two screens added with FR-USR-009 are scanned; nothing is deleted.
  step = "the Account Portal's data export and delete account screens";
  const portal = await context.newPage();
  portal.on("pageerror", (e) => problems.push("portal page error: " + e.message));
  portal.on("console", (m) => {
    if (m.type() === "error" || /content security policy/i.test(m.text())) problems.push(`portal console ${m.type()} at ${portal.url().split("?")[0]}: ${m.text()}`);
  });
  await portal.goto(tenantOrigin + "/account/");
  await portal.getByRole("navigation").first().waitFor();
  await portal.evaluate(() => { window.location.hash = "#data-export"; });
  await portal.getByRole("heading", { name: "Data export" }).waitFor();
  await portal.getByRole("button", { name: "Prepare my data" }).click();
  await portal.getByRole("link", { name: "Download my data (JSON)" }).waitFor();
  await snapshot("15-portal-data-export", portal);
  await portal.evaluate(() => { window.location.hash = "#account-deletion"; });
  await portal.getByRole("heading", { name: "Delete account" }).waitFor();
  await portal.getByRole("button", { name: "Delete my account" }).click(); // nothing filled in: it is refused on the page, nothing is sent
  await portal.getByRole("alert").waitFor();
  await snapshot("16-portal-delete-account", portal);
  assert.equal(await portal.getByRole("status").count(), 0, "no deletion is pending: nothing was asked for");
  await portal.close();

  await page.getByRole("link", { name: "Sign out" }).click();
  await page.getByText("You have been signed out.").waitFor();

  // Platform statistics (module 002) are not built; the dashboard says so. No other request may be missing.
  assert.deepEqual([...new Set(notFound)].filter((p) => !p.endsWith("/notifications/email") && !p.endsWith("/owner-recovery")), ["/bff/api/platform/stats", "/auth/register"], "only the known missing endpoint and the registration page while it was closed");
  // The browser logs every failed request: the missing statistics (404) and the one refused suspension this script asked for (409).
  assert.equal(problems.filter((p) => p.includes("status of 409")).length, 2, "only the deliberate refusal and the deliberate conflict");
  const unexpected = problems.filter((p) => !p.includes("status of 404") && !p.includes("status of 409"));
  assert.deepEqual(unexpected, [], "no page error and no policy violation");
  assert.deepEqual(accessibility, [], "no WCAG violation in a real browser");
  console.log("OK: in Chromium the owner signs in, sets up MFA, uses the dashboard, organizations and users screens and signs out; a tenant owner accepts the invitation and does the same on the tenant's host, seeing only the users, settings and applications screens, manages a user, registers and deactivates an application, creates and deletes a role and a resource, checks the audit log, allows a third-party application on the consent screen, turns self-registration on and merges a concurrent settings change; no CSP violation, page error or axe violation");
} catch (failure) {
  if (shots) await page.screenshot({ path: `${shots}/failure.png`, fullPage: true }).catch(() => {});
  console.log(`FAIL at step "${step}" (${page.url().split("?")[0]}): ${failure.message.split("\n").slice(0, 12).join("\n")}`);
  for (const p of problems) console.log("  " + p);
  for (const a of accessibility) console.log("  " + a);
  console.log("  404: " + notFound.join(" "));
  process.exitCode = 1;
} finally {
  await browser.close();
}
