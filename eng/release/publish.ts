import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { writeFileSync } from "node:fs";
import { join, resolve } from "node:path";
import { parseArgs } from "node:util";
import { libraryPackages } from "./packages.ts";
import {
  archiveHash,
  nugetSource,
  packageVersion,
  readPackageSet,
  verifiedPublication,
  type Archive,
} from "./release-set.ts";

const root = resolve(import.meta.dirname, "../..");
const { values } = parseArgs({
  options: {
    manifest: { type: "string" },
    verification: { type: "string" },
    version: { type: "string" },
    check: { type: "boolean" },
    validate: { type: "boolean" },
  },
  allowPositionals: false,
});
assert(
  (values.manifest && !values.version) ||
    (values.check && values.version && !values.manifest),
  "Usage: node eng/release/publish.ts --check --version SEMVER, or --manifest FILE --verification FILE [--check]",
);
if (values.version) packageVersion(values.version);

// Preparation may run only once for a version. Existing artifacts must be reused
// with --manifest, not replaced by a fresh pack on a later workflow run.
if (
  values.version &&
  process.env.GITHUB_TOKEN &&
  process.env.GITHUB_REPOSITORY
) {
  assert.equal(
    process.env.GITHUB_RUN_ATTEMPT ?? "1",
    "1",
    "Do not repack a release on a workflow retry; reuse the retained archives.",
  );
  const url = `https://api.github.com/repos/${process.env.GITHUB_REPOSITORY}/actions/artifacts?name=${encodeURIComponent(`release-${values.version}`)}`;
  const response = await fetch(url, {
    headers: {
      Authorization: `Bearer ${process.env.GITHUB_TOKEN}`,
      Accept: "application/vnd.github+json",
      "X-GitHub-Api-Version": "2022-11-28",
    },
    signal: AbortSignal.timeout(30_000),
  });
  assert(
    response.ok,
    "Cannot check retained release artifacts; refuse to repack.",
  );
  const retainedRelease = await fetch(
    `https://api.github.com/repos/${process.env.GITHUB_REPOSITORY}/releases/tags/gloaming-v${values.version}`,
    {
      headers: {
        Authorization: `Bearer ${process.env.GITHUB_TOKEN}`,
        Accept: "application/vnd.github+json",
      },
      signal: AbortSignal.timeout(30_000),
    },
  );
  assert(
    retainedRelease.status === 404,
    "This version already has a retained release, or its state cannot be checked; reuse the archives.",
  );
  const previous = (await response.json()) as { total_count: number };
  assert.equal(
    previous.total_count,
    0,
    "This version already has retained artifacts; verify and publish that set instead of repacking.",
  );
}
const selected = values.manifest
  ? readPackageSet(
      resolve(values.manifest),
      libraryPackages(root).map((item) => item.id),
    )
  : undefined;
if (selected)
  assert.equal(
    selected.kind,
    "release",
    "Never publish a development snapshot.",
  );
const version = selected?.version ?? packageVersion(values.version!);
assert(!version.includes("-local."), "Select a hosted release version.");
if (values.validate) {
  assert(
    values.manifest && values.verification && selected,
    "Validate an existing manifest and verification receipt.",
  );
  verifiedPublication(resolve(values.manifest), resolve(values.verification));
  assert.equal(
    process.env.GITHUB_SHA ?? selected.source.revision,
    selected.source.revision,
    "Use the verified source tag.",
  );
  console.log(
    "PASS exact retained publication inputs; no NuGet credentials requested.",
  );
  process.exit(0);
}
const ids = selected?.packages ?? libraryPackages(root).map((item) => item.id);
for (const id of ids) {
  const response = await fetch(
    `https://api.nuget.org/v3-flatcontainer/${id.toLowerCase()}/index.json`,
    { signal: AbortSignal.timeout(30_000) },
  );
  assert(
    response.status === 404 || response.ok,
    `Cannot determine version availability: ${id} (${response.status})`,
  );
  if (response.ok) {
    const { versions } = (await response.json()) as { versions: string[] };
    assert(
      !versions.includes(version),
      `Version already hosted: ${id} ${version}. Never overwrite or silently skip it.`,
    );
  }
}
console.log(
  `Available on nuget.org: ${ids.length} package versions at ${version}. Ownership and trusted-publishing policy must also be established by the package owner.`,
);
if (values.check) process.exit(0);

assert(
  selected && values.manifest && values.verification,
  "Publish only an explicitly selected, verified package set.",
);
verifiedPublication(resolve(values.manifest), resolve(values.verification));
const revision = spawnSync("git", ["rev-parse", "HEAD"], {
  cwd: root,
  encoding: "utf8",
});
assert.equal(revision.status, 0, "Cannot identify publishing source revision.");
assert.equal(
  revision.stdout.trim(),
  selected.source.revision,
  "Publish from the verified source checkout.",
);
const clean = spawnSync(
  "git",
  ["status", "--porcelain=v1", "--untracked-files=normal"],
  { cwd: root, encoding: "utf8" },
);
assert(
  clean.status === 0 && clean.stdout.length === 0,
  "Publish from clean committed inputs.",
);
const key = process.env.NUGET_API_KEY;
assert(
  key,
  "NUGET_API_KEY must come from the configured Gloaming publishing identity.",
);
const receipt = join(selected.feed, `published.${version}.json`);
const uploaded: string[] = [];
// No skip-duplicate flag: partial upload recovery needs explicit verification of
// already hosted packages, not a successful exit that hides mismatched artifacts.
for (const entry of selected.archives) {
  assert.equal(
    archiveHash(join(selected.feed, entry.file)),
    entry.sha256,
    "Upload archive changed after verification.",
  );
  const symbolArchive: Archive | undefined = selected.symbols.find(
    (item) => item.file === entry.file.replace(/\.nupkg$/, ".snupkg"),
  );
  assert(symbolArchive, "Missing matching symbol archive.");
  assert.equal(
    archiveHash(join(selected.feed, symbolArchive.file)),
    symbolArchive.sha256,
    "Symbol archive changed after verification.",
  );
  const result = spawnSync(
    process.env.DOTNET_HOST_PATH ?? "dotnet",
    [
      "nuget",
      "push",
      join(selected.feed, entry.file),
      "--api-key",
      key,
      "--source",
      nugetSource,
    ],
    { encoding: "utf8", timeout: 180_000 },
  );
  if (result.error || result.status !== 0) {
    writeFileSync(
      join(selected.feed, `partial-upload.${version}.json`),
      JSON.stringify(
        { version, source: selected.source, uploaded, failed: entry.file },
        null,
        2,
      ) + "\n",
      { flag: "wx" },
    );
    throw new Error(
      `Upload failed for ${entry.file}; inspect the partial-upload receipt. Already uploaded versions remain immutable.`,
    );
  }
  uploaded.push(entry.file);
}
writeFileSync(
  receipt,
  JSON.stringify(
    {
      version,
      source: selected.source,
      repository: selected.repository,
      uploadedAt: new Date().toISOString(),
      archives: selected.archives,
      symbols: selected.symbols,
    },
    null,
    2,
  ) + "\n",
  { flag: "wx" },
);
console.log(
  `Uploaded retained archives. Hosted verification is still required. Receipt: ${receipt}`,
);
