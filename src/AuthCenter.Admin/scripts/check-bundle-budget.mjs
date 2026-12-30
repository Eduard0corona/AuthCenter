// Fails the build when the JavaScript of the console or of the organizations panel grows past its
// budget (gzip sizes, the transfer cost). The first visit loads the entry and what it imports statically,
// which the built page lists as modulepreload; route chunks load on demand.
import { readdirSync, readFileSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { gzipSync } from "node:zlib";

const bundles = [
  { name: "Console", folder: "dist", page: "index.html", firstKb: 110, chunkKb: 45, totalKb: 420 },
  { name: "Organizations panel", folder: "dist-organizations", page: "organizations.html", firstKb: 110, chunkKb: 45, totalKb: 155 }
];

const problems = bundles.flatMap(check);
if (problems.length) {
  console.error(problems.join("\n"));
  console.error("Split the code (lazy routes, lighter dependencies) or raise the budget in scripts/check-bundle-budget.mjs with a reason.");
  process.exit(1);
}

function check(budget) {
  const folder = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..", budget.folder);
  const assets = path.join(folder, "assets");
  const files = readdirSync(assets).filter((file) => file.endsWith(".js"));
  if (files.length === 0) throw new Error(`No JavaScript in ${assets}: run npm run build first.`);

  const page = readFileSync(path.join(folder, budget.page), "utf8");
  const first = new Set([...page.matchAll(/<(?:script|link rel="modulepreload")[^>]* (?:src|href)="[^"]*\/([^"/]+\.js)"/g)].map((match) => match[1]));
  const sizes = files.map((file) => ({ file, kb: gzipSync(readFileSync(path.join(assets, file))).length / 1024 })).sort((a, b) => b.kb - a.kb);
  const isFirst = (item) => first.has(item.file);
  const sum = (items) => items.reduce((total, item) => total + item.kb, 0);
  const firstLoad = sum(sizes.filter(isFirst));
  const found = [];
  if (!first.size || sizes.filter(isFirst).length !== first.size) found.push(`${budget.name}: the JavaScript that ${budget.page} loads was not found.`);
  if (firstLoad > budget.firstKb) found.push(`${budget.name}: first load (${[...first].join(", ")}): ${firstLoad.toFixed(1)} KB gzip > ${budget.firstKb} KB.`);
  const onDemand = sizes.filter((item) => !isFirst(item));
  for (const item of onDemand.filter((item) => item.kb > budget.chunkKb))
    found.push(`${budget.name}: chunk ${item.file}: ${item.kb.toFixed(1)} KB gzip > ${budget.chunkKb} KB.`);
  const total = sum(sizes);
  if (total > budget.totalKb) found.push(`${budget.name}: all JavaScript: ${total.toFixed(1)} KB gzip > ${budget.totalKb} KB.`);

  console.log(`${budget.name} bundle: first load ${firstLoad.toFixed(1)} KB in ${first.size} files, largest chunk ${onDemand[0]?.kb.toFixed(1) ?? "0"} KB, total ${total.toFixed(1)} KB (gzip, ${files.length} files).`);
  return found;
}
