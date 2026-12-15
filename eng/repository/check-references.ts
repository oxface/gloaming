import { execFileSync } from "node:child_process";
import { checkRepository } from "./references.ts";

const root = execFileSync("git", ["rev-parse", "--show-toplevel"], {
  encoding: "utf8",
}).trim();
const { checked, issues } = checkRepository(root);
for (const { file, line, target, reason } of issues)
  console.error(`${file}:${line}: ${target}: ${reason}`);
console.log(
  `Checked ${checked} local Markdown targets. ${issues.length} broken references.`,
);
if (issues.length) process.exitCode = 1;
