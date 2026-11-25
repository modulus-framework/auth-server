// Spike S4 E1: axe-core over the server-rendered login page (jsdom: no layout, so colour-contrast is not evaluated here).
import { createRequire } from "node:module";
import { readFileSync } from "node:fs";
const require = createRequire(new URL("../../web/package.json", import.meta.url));
const { JSDOM } = require("jsdom");
const axe = require("axe-core");
const html = readFileSync(process.argv[2], "utf8");
const dom = new JSDOM(html, { runScripts: "outside-only", pretendToBeVisual: true });
dom.window.eval(axe.source);
const results = await dom.window.axe.run(dom.window.document, { runOnly: { type: "tag", values: ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa", "best-practice"] } });
console.log(`axe ${axe.version}: violations=${results.violations.length} passes=${results.passes.length} incomplete=${results.incomplete.length}`);
for (const v of results.violations) console.log(" -", v.id, v.impact, v.help, v.nodes.map((n) => n.target.join(" ")).join(" | "));
for (const v of results.incomplete) console.log(" ? incomplete:", v.id);
process.exit(results.violations.length ? 1 : 0);
