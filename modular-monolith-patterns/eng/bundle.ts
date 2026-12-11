import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import {
  closeSync,
  constants,
  fstatSync,
  lstatSync,
  mkdirSync,
  mkdtempSync,
  openSync,
  readFileSync,
  readdirSync,
  renameSync,
  rmSync,
  writeFileSync,
} from "node:fs";
import { join, resolve } from "node:path";

const root = resolve(import.meta.dirname, "..");

// Inputs are read only from regular files, never through a link to content elsewhere.
function readRegularFile(path: string) {
  assert(lstatSync(path).isFile(), `${path} is not a regular file.`);
  const descriptor = openSync(
    path,
    constants.O_RDONLY | (constants.O_NOFOLLOW ?? 0),
  );
  try {
    assert(fstatSync(descriptor).isFile(), `${path} is not a regular file.`);
    return readFileSync(descriptor);
  } finally {
    closeSync(descriptor);
  }
}

const metadata = JSON.parse(
  readRegularFile(join(root, "package.json")).toString("utf8"),
) as { name: string; version: string };
const documents = readdirSync(root)
  .filter((name) => name.endsWith(".md"))
  .sort()
  .map(
    (name) =>
      [name, readRegularFile(join(root, name)).toString("utf8")] as const,
  );
const license = readRegularFile(resolve(root, "../LICENSE"));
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
for (const [name, source] of documents) {
  const content = source.replaceAll(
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
// Replace the copied license by rename, so an existing link is replaced rather than written through.
const staging = mkdtempSync(join(root, ".license-"));
try {
  writeFileSync(join(staging, "LICENSE"), license, { flag: "wx" });
  renameSync(join(staging, "LICENSE"), join(root, "LICENSE"));
} finally {
  rmSync(staging, { recursive: true, force: true });
}
console.log(
  `Bundled ${Object.keys(files).length} skill documents for ${metadata.name}@${metadata.version}.`,
);
