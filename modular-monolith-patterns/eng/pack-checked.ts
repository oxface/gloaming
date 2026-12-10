import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import {
  constants,
  copyFileSync,
  lstatSync,
  mkdirSync,
  mkdtempSync,
  readdirSync,
  rmSync,
  type Stats,
  writeFileSync,
} from "node:fs";
import { join, parse, resolve, sep } from "node:path";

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

// Every existing component of the destination path must be a real directory that only the
// current user (or root, for ancestors) can change, so the checked path cannot be redirected.
function trustedDirectory(path: string) {
  const uid = process.getuid?.();
  const { root } = parse(path);
  let current = root;
  let status: Stats | undefined;
  for (const part of ["", ...path.slice(root.length).split(sep)]) {
    current = join(current, part);
    try {
      status = lstatSync(current);
    } catch (error) {
      if ((error as NodeJS.ErrnoException).code === "ENOENT") return undefined;
      throw error;
    }
    assert(!status.isSymbolicLink(), `${current} is a symbolic link.`);
    assert(status.isDirectory(), `${current} is not a directory.`);
    if (uid === undefined) continue;
    assert(
      status.uid === uid || (status.uid === 0 && current !== path),
      `${current} is owned by another user.`,
    );
    assert(
      (status.mode & 0o002) === 0 || (status.mode & 0o1000) !== 0,
      `${current} is writable by other users.`,
    );
  }
  return status;
}

const output = resolve(destination);
trustedDirectory(output);
mkdirSync(output, { recursive: true });
const created = trustedDirectory(output);
assert(created);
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
  const final = trustedDirectory(output);
  assert(
    final?.dev === created.dev && final.ino === created.ino,
    "The output directory changed while packing.",
  );
  copyFileSync(
    join(staging, filename),
    join(output, filename),
    constants.COPYFILE_EXCL,
  );
  console.log(`Checked ${join(output, filename)}`);
} finally {
  rmSync(staging, { recursive: true, force: true });
}
