// The Account Portal's devices screen in a real browser (FR-ACC-001, FR-SES-009). Run by scripts/compose-account-device-check.py, which reads the one line of JSON printed here.
// Arguments: <sign-in|approve> <profile directory> <portal origin> <email> <password> <device label>. A profile directory is one browser: its device key stays in it between runs.
// `sign-in` signs in and registers this browser under the label if the device page offers it; `approve` signs in and approves the waiting device of that label.
import { readFileSync } from "node:fs";
import { createRequire } from "node:module";
import { chromium } from "@playwright/test";

const [command, profile, origin, email, password, label] = process.argv.slice(2);
const axe = readFileSync(createRequire(import.meta.url).resolve("axe-core/axe.min.js"), "utf8");
const context = await chromium.launchPersistentContext(profile, {
  ignoreHTTPSErrors: true, // the development certificate
  ...(process.env.CHROMIUM_PATH ? { executablePath: process.env.CHROMIUM_PATH } : {}),
});
try {
  await context.clearCookies(); // every run is a new sign-in
  const page = await context.newPage();
  const problems = [];
  page.on("console", (message) => message.type() === "error" && problems.push(message.text()));
  page.on("pageerror", (error) => problems.push(String(error)));

  await page.goto(origin + "/account/");
  await page.fill("#username", email);
  await page.fill("#password", password);
  await page.click("button[type=submit]");

  // The device page either proves the key it holds and moves on by itself, or offers to register one.
  const portal = page.getByRole("navigation", { name: /account sections/i });
  const register = page.locator("#register:not([hidden])");
  await portal.or(register).waitFor({ timeout: 30000 });
  const registered = (await register.count()) > 0;
  if (registered) {
    await page.fill("#label", label);
    await page.click("#enroll");
    await portal.waitFor({ timeout: 30000 });
  }

  let text = "";
  if (command === "approve") {
    await page.goto(origin + "/account/#devices");
    await page.getByRole("button", { name: `Approve: ${label}` }).click();
    await page.getByRole("button", { name: "Yes, approve it" }).click();
    await page.getByText("The device was approved.").or(page.getByRole("alert")).waitFor({ timeout: 30000 });
    text = await page.locator("main").innerText();
    await page.evaluate(axe); // evaluated through the debugging protocol, so the page's own policy stays as it is
    const found = await page.evaluate(async () => (await window.axe.run(document, { runOnly: { type: "tag", values: ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"] } })).violations.map((v) => `axe ${v.id}: ${v.nodes.map((n) => n.target.join(" ")).join(", ")}`));
    problems.push(...found);
  }
  console.log(JSON.stringify({ registered, text, problems }));
} catch (error) {
  // Say where the browser is, so a stall can be told from the check's output.
  const page = context.pages().at(-1);
  console.error("STALLED at " + page?.url() + " :: " + (await page?.locator("body").innerText().catch(() => ""))?.slice(0, 600).replace(/\s+/g, " "));
  throw error;
} finally {
  await context.close();
}
