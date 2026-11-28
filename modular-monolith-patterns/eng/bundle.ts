import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import {
  copyFileSync,
  mkdirSync,
  readFileSync,
  readdirSync,
  rmSync,
  writeFileSync,
} from "node:fs";
import { join, resolve } from "node:path";

const root = resolve(import.meta.dirname, "..");
const metadata = JSON.parse(
  readFileSync(join(root, "package.json"), "utf8"),
) as { name: string; version: string };
const revision = spawnSync("git", ["rev-parse", "HEAD"], {
  cwd: root,
  encoding: "utf8",
});
assert.equal(
  revision.status,
  0,
  "Build the bundle from its Git source checkout.",
);
const sha = revision.stdout.trim();
assert.match(sha, /^[0-9a-f]{40}$/);
const status = spawnSync(
  "git",
  ["status", "--porcelain=v1", "--untracked-files=normal"],
  { cwd: root, encoding: "utf8" },
);
assert.equal(status.status, 0);
if (
  process.env.GITHUB_ACTIONS === "true" &&
  process.env.GITHUB_REF?.startsWith("refs/tags/")
) {
  assert.equal(
    status.stdout,
    "",
    "Release bundles require clean committed inputs.",
  );
  assert.equal(process.env.GITHUB_SHA, sha);
  assert.equal(
    process.env.GITHUB_REF,
    `refs/tags/modular-monolith-patterns-v${metadata.version}`,
  );
}
const output = join(root, "dist/skill");
rmSync(join(root, "dist"), { recursive: true, force: true });
const compile = spawnSync(
  process.execPath,
  [join(root, "node_modules/typescript/bin/tsc")],
  {
    cwd: root,
    stdio: "inherit",
  },
);
assert.equal(compile.status, 0, "Compile the skill installer before bundling.");
mkdirSync(output, { recursive: true });
const files: Record<string, string> = {};
for (const name of readdirSync(root)
  .filter((name) => name.endsWith(".md"))
  .sort()) {
  const content = readFileSync(join(root, name), "utf8").replaceAll(
    "https://github.com/oxface/gloaming/blob/main/",
    `https://github.com/oxface/gloaming/blob/${sha}/`,
  );
  writeFileSync(join(output, name), content);
  files[name] = createHash("sha256").update(content).digest("hex");
}
assert(files["SKILL.md"] && files["README.md"]);
writeFileSync(
  join(output, "bundle.json"),
  JSON.stringify(
    {
      schemaVersion: 1,
      name: metadata.name,
      version: metadata.version,
      source: { revision: sha, clean: status.stdout.length === 0 },
      files,
    },
    null,
    2,
  ) + "\n",
);
copyFileSync(resolve(root, "../LICENSE"), join(root, "LICENSE"));
console.log(
  `Bundled ${Object.keys(files).length} skill documents for ${metadata.name}@${metadata.version}.`,
);
