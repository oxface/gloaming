import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { randomBytes } from "node:crypto";
import {
  constants,
  copyFileSync,
  existsSync,
  mkdirSync,
  mkdtempSync,
  readFileSync,
  readdirSync,
  rmSync,
  writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { parseArgs } from "node:util";
import { libraryPackages } from "./packages.ts";
import {
  archiveHash,
  packageVersion,
  repositoryUrl,
  sourceIdentity,
} from "./release-set.ts";

const root = resolve(import.meta.dirname, "../..");
const { values } = parseArgs({
  options: {
    output: { type: "string", short: "o" },
    version: { type: "string" },
    help: { type: "boolean", short: "h" },
  },
  allowPositionals: false,
});

if (values.help) {
  console.log(`Usage: npm --prefix eng/release run pack -- [--output DIRECTORY] [--version SEMVER]

Pack all Gloaming libraries and symbols without running tests.
Default: a unique development version. --version requires clean committed inputs.
Default feed: ${join(root, ".artifacts", "local-feed")}
Relative output paths resolve from the repository root.
DOTNET_HOST_PATH can select the dotnet executable.`);
  process.exit(0);
}

assert(
  values.output === undefined || values.output.trim().length > 0,
  "Output directory must not be blank.",
);
const feed = resolve(root, values.output ?? ".artifacts/local-feed");
const packages = libraryPackages(root);
const prefix = /<VersionPrefix>(\d+\.\d+\.\d+)<\/VersionPrefix>/.exec(
  readFileSync(join(root, "src", "Directory.Build.props"), "utf8"),
)?.[1];
assert(
  prefix,
  "Expected a three-part VersionPrefix in src/Directory.Build.props.",
);
// The letter keeps the random component nonnumeric, including leading zeroes.
const version =
  values.version === undefined
    ? `${prefix}-local.${Date.now()}.g${randomBytes(4).toString("hex")}`
    : packageVersion(values.version);
const kind = values.version === undefined ? "local" : "release";
assert(
  kind === "local" || !version.includes("-local."),
  "Explicit releases cannot use local snapshot versions.",
);
const dotnet = process.env.DOTNET_HOST_PATH ?? "dotnet";
const revision = spawnSync("git", ["rev-parse", "HEAD"], {
  cwd: root,
  encoding: "utf8",
});
const inventory = spawnSync(
  "git",
  ["ls-files", "--cached", "--others", "--exclude-standard", "-z"],
  { cwd: root, encoding: "utf8" },
);
assert.equal(revision.status, 0, "Cannot identify package source revision.");
assert.equal(inventory.status, 0, "Cannot identify package source inputs.");
const status = spawnSync(
  "git",
  ["status", "--porcelain=v1", "--untracked-files=normal"],
  { cwd: root, encoding: "utf8" },
);
assert.equal(status.status, 0, "Cannot inspect release inputs.");
const clean = status.stdout.length === 0;
assert(
  kind === "local" || clean,
  "Explicit release versions require a clean committed worktree, including untracked files.",
);
const source = {
  revision: revision.stdout.trim(),
  ...sourceIdentity(root, inventory.stdout.split("\0").filter(Boolean)),
  clean,
};
// Refuse collisions before any build; interrupted versions remain reserved for inspection.
assert(
  !existsSync(join(feed, `gloaming.${version}.json`)),
  "This package version already exists in the output feed.",
);
for (const item of packages)
  for (const extension of ["nupkg", "snupkg"])
    assert(
      !existsSync(join(feed, `${item.id}.${version}.${extension}`)),
      "Never overwrite an existing package version.",
    );

const staging = mkdtempSync(join(tmpdir(), "gloaming-pack-"));
try {
  for (const item of packages) {
    console.log(`Packing ${item.id}`);
    const result = spawnSync(
      dotnet,
      [
        "pack",
        item.project,
        "--configuration",
        "Release",
        "--output",
        staging,
        `-p:Version=${version}`,
        `-p:PackageVersion=${version}`,
        `-p:FileVersion=${version.split("-")[0]}.0`,
        "-p:IncludeSymbols=true",
        "-p:SymbolPackageFormat=snupkg",
        "-p:ContinuousIntegrationBuild=true",
        `-p:RepositoryCommit=${source.revision}`,
        `-p:GloamingReadmeRef=${source.revision}`,
        `-p:RepositoryUrl=${repositoryUrl}`,
        `-p:PackageProjectUrl=${repositoryUrl}`,
        "--nologo",
      ],
      { cwd: root, stdio: "inherit", timeout: 600_000 },
    );
    assert(!result.error, `Packing ${item.id}: ${result.error?.message}`);
    assert.equal(result.status, 0, `Packing ${item.id} failed.`);
  }

  const archives = packages.map((item) => `${item.id}.${version}.nupkg`);
  const symbols = packages.map((item) => `${item.id}.${version}.snupkg`);
  assert.deepEqual(
    readdirSync(staging)
      .filter((name) => name.endsWith(".snupkg"))
      .sort(),
    [...symbols].sort(),
    "Every library needs its matching symbols archive.",
  );
  assert.deepEqual(
    readdirSync(staging)
      .filter((name) => name.endsWith(".nupkg"))
      .sort(),
    [...archives].sort(),
    "The packed archives must match the library inventory.",
  );

  const after = spawnSync(
    "git",
    ["ls-files", "--cached", "--others", "--exclude-standard", "-z"],
    { cwd: root, encoding: "utf8" },
  );
  assert.equal(after.status, 0);
  assert.equal(
    sourceIdentity(root, after.stdout.split("\0").filter(Boolean)).sha256,
    source.sha256,
    "Source inputs changed while packing; discard this attempt.",
  );
  const revisionAfter = spawnSync("git", ["rev-parse", "HEAD"], {
    cwd: root,
    encoding: "utf8",
  });
  assert.equal(
    revisionAfter.stdout.trim(),
    source.revision,
    "Source revision changed while packing.",
  );
  if (kind === "release") {
    const cleanAfter = spawnSync(
      "git",
      ["status", "--porcelain=v1", "--untracked-files=normal"],
      { cwd: root, encoding: "utf8" },
    );
    assert(
      cleanAfter.status === 0 && cleanAfter.stdout.length === 0,
      "Release inputs became dirty while packing.",
    );
  }
  // Build every package before adding this version to the persistent feed.
  mkdirSync(feed, { recursive: true });
  const copied: string[] = [];
  const snapshot = join(feed, `gloaming.${version}.json`);
  try {
    for (const archive of [...archives, ...symbols]) {
      const destination = join(feed, archive);
      copyFileSync(
        join(staging, archive),
        destination,
        constants.COPYFILE_EXCL,
      );
      copied.push(destination);
    }
    writeFileSync(
      snapshot,
      JSON.stringify(
        {
          schemaVersion: 1,
          kind,
          version,
          feed,
          repository: repositoryUrl,
          source,
          packages: packages.map((item) => item.id),
          archives: archives.map((file) => ({
            file,
            sha256: archiveHash(join(feed, file)),
          })),
          symbols: symbols.map((file) => ({
            file,
            sha256: archiveHash(join(feed, file)),
          })),
        },
        null,
        2,
      ) + "\n",
      { flag: "wx" },
    );
  } catch (failure) {
    for (const file of copied) rmSync(file, { force: true });
    throw failure;
  }

  console.log(`Packed ${packages.length} Gloaming packages.
Feed: ${feed}
Version: ${version}
Snapshot: ${snapshot}`);
} finally {
  rmSync(staging, { recursive: true, force: true });
}
