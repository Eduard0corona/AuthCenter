// Fails the build when the JavaScript of the console or of the organizations panel grows past its
// budget (gzip sizes, the transfer cost). The entry chunk loads on every page; route chunks load on demand.
import { readdirSync, readFileSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { gzipSync } from "node:zlib";

const bundles = [
  { name: "Console", folder: "dist", entry: "index", entryKb: 110, chunkKb: 45, totalKb: 420 },
  { name: "Organizations panel", folder: "dist-organizations", entry: "organizations", entryKb: 110, chunkKb: 45, totalKb: 155 }
];

const problems = bundles.flatMap(check);
if (problems.length) {
  console.error(problems.join("\n"));
  console.error("Split the code (lazy routes, lighter dependencies) or raise the budget in scripts/check-bundle-budget.mjs with a reason.");
  process.exit(1);
}

function check(budget) {
  const assets = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..", budget.folder, "assets");
  const files = readdirSync(assets).filter((file) => file.endsWith(".js"));
  if (files.length === 0) throw new Error(`No JavaScript in ${assets}: run npm run build first.`);

  const sizes = files.map((file) => ({ file, kb: gzipSync(readFileSync(path.join(assets, file))).length / 1024 })).sort((a, b) => b.kb - a.kb);
  const entry = sizes.find((item) => item.file.startsWith(`${budget.entry}-`));
  const found = [];
  if (!entry) found.push(`${budget.name}: the entry chunk (${budget.entry}-*.js) was not found.`);
  else if (entry.kb > budget.entryKb) found.push(`${budget.name}: entry ${entry.file}: ${entry.kb.toFixed(1)} KB gzip > ${budget.entryKb} KB.`);
  for (const item of sizes.filter((item) => item !== entry && item.kb > budget.chunkKb))
    found.push(`${budget.name}: chunk ${item.file}: ${item.kb.toFixed(1)} KB gzip > ${budget.chunkKb} KB.`);
  const total = sizes.reduce((sum, item) => sum + item.kb, 0);
  if (total > budget.totalKb) found.push(`${budget.name}: all JavaScript: ${total.toFixed(1)} KB gzip > ${budget.totalKb} KB.`);

  console.log(`${budget.name} bundle: entry ${entry?.kb.toFixed(1) ?? "?"} KB, largest chunk ${sizes.find((item) => item !== entry)?.kb.toFixed(1) ?? "0"} KB, total ${total.toFixed(1)} KB (gzip, ${files.length} files).`);
  return found;
}
