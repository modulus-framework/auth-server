// One sign-in in a real browser up to where the device step leaves it (FR-AUT-009, FR-SES-007). Run by scripts/compose-device-check.py, which reads the one line of JSON printed here.
// Arguments: <profile directory> <authorize URL> <username> <password> [second-step code]. A profile directory is one browser: its device key stays in it between runs. DEVICE_ENROLL_CODE types an enrollment code on the device page.
import { chromium } from "@playwright/test";

const [profile, url, username, password, code] = process.argv.slice(2);
const context = await chromium.launchPersistentContext(profile, process.env.CHROMIUM_PATH ? { executablePath: process.env.CHROMIUM_PATH } : {});
try {
  await context.clearCookies(); // every run is a new sign-in
  const page = await context.newPage();
  const problems = [];
  page.on("console", (message) => message.type() === "error" && problems.push(message.text()));
  page.on("pageerror", (error) => problems.push(String(error)));
  let callback;
  const arrived = new Promise((resolve) => page.on("request", (request) => request.url().startsWith("http://127.0.0.1:9/") && resolve((callback = request.url()))));
  await page.route("http://127.0.0.1:9/**", (route) => route.fulfill({ status: 200, body: "callback" }));

  await page.goto(url);
  await page.fill("#username", username);
  await page.fill("#password", password);
  await page.click("button[type=submit]");
  if (code) {
    await page.fill("#code", code);
    await page.click("button[type=submit]");
  }

  // The device page: the script either proves the key it holds and moves on by itself, or offers to register one.
  const stops = page.locator("#register:not([hidden]), p.error[role=alert]");
  let registered = false;
  for (;;) {
    const next = await Promise.race([arrived.then(() => "callback"), stops.first().waitFor({ timeout: 30000 }).then(() => "stopped", async (error) => {
      // Report where the browser is, so a stall is diagnosable from the check's output.
      console.error("STALLED at " + page.url() + " :: " + (await page.locator("body").innerText().catch(() => "")).slice(0, 400).replace(/\s+/g, " "));
      throw error;
    })]);
    if (next === "callback" || !(await page.locator("#register:not([hidden])").count()) || registered) break;
    registered = true;
    // An administrator's enrollment code (FR-SES-009), when the run has one.
    if (process.env.DEVICE_ENROLL_CODE) await page.fill("#code", process.env.DEVICE_ENROLL_CODE);
    // Making the key and signing take a moment: the form is sent after the click returns.
    await Promise.all([page.waitForEvent("framenavigated", { timeout: 30000 }), page.click("#enroll")]);
  }
  const text = callback ? "" : await page.locator("main").innerText();
  console.log(JSON.stringify({ callback: callback ?? null, registered, text, problems }));
} finally {
  await context.close();
}
