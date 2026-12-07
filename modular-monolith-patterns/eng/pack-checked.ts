import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import {
  constants,
  copyFileSync,
  mkdirSync,
  mkdtempSync,
  readdirSync,
  rmSync,
  writeFileSync,
} from "node:fs";
import { join, resolve } from "node:path";

const [destination, ...extra] = process.argv.slice(2);
assert(
  destination && extra.length === 0,
  "Usage: npm run pack:check -- DIRECTORY",
);
const npm = process.env.npm_execpath;
assert(npm, "Run this command through npm.");

if (process.env.GITHUB_ACTIONS === "true") {
  const git = (...args: string[]) =>
    execFileSync("git", args, { encoding: "utf8" }).trim();
  assert.equal(
    git("rev-parse", "HEAD"),
    // A release recovery run packs its tagged commit rather than the dispatching commit.
    process.env.GLOAMING_RELEASE_SHA || process.env.GITHUB_SHA,
    "Check out the exact candidate before packing.",
  );
  assert.equal(
    git("status", "--porcelain"),
    "",
    "Release bundles require clean committed inputs.",
  );
}

const run = (...args: string[]) =>
  execFileSync(process.execPath, [npm, ...args], { stdio: "inherit" });
const output = resolve(destination);
mkdirSync(output, { recursive: true });
assert.deepEqual(
  readdirSync(output),
  [],
  "Use an empty output directory for the checked tarball.",
);
const staging = mkdtempSync(join(output, ".candidate-"));
try {
  run("run", "check:source");
  run("run", "build");
  const metadata = execFileSync(
    process.execPath,
    [npm, "pack", "--ignore-scripts", "--json", "--pack-destination", staging],
    { encoding: "utf8", stdio: ["ignore", "pipe", "inherit"] },
  );
  const manifest = join(staging, "pack.json");
  writeFileSync(manifest, metadata);
  const entries = Object.values(JSON.parse(metadata)) as { filename: string }[];
  const filename = entries[0]?.filename;
  assert(
    entries.length === 1 && filename && /^[^/\\]+\.tgz$/.test(filename),
    "npm pack must produce one tarball.",
  );
  execFileSync(process.execPath, [npm, "run", "test:packed"], {
    env: { ...process.env, GLOAMING_SKILL_PACK_MANIFEST: manifest },
    stdio: "inherit",
  });
  copyFileSync(
    join(staging, filename),
    join(output, filename),
    constants.COPYFILE_EXCL,
  );
  console.log(`Checked ${join(output, filename)}`);
} finally {
  rmSync(staging, { recursive: true, force: true });
}
