import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { existsSync, readFileSync, readdirSync } from "node:fs";
import { basename, dirname, join, resolve } from "node:path";

export const repositoryUrl = "https://github.com/oxface/gloaming";
export const nugetSource = "https://api.nuget.org/v3/index.json";
export const umbrineRoots = [
  "ActorIdentity",
  "ActorIdentity.AspNetCore",
  "Tenancy",
  "Tenancy.AspNetCore",
  "Persistence.EntityFrameworkCore",
  "Auditing.EntityFrameworkCore",
  "Messaging.EntityFrameworkCore.Postgres",
  "Messaging.EntityFrameworkCore.Hosting",
  "Agents.EntityFrameworkCore",
  "Agents.Workflows",
  "Agents.Workflows.EntityFrameworkCore",
  "Conversations.EntityFrameworkCore",
  "Evaluations",
].map((name) => `Gloaming.${name}`);
export const umbrinePackages = [
  ...umbrineRoots,
  "Gloaming.EntityFrameworkCore",
  "Gloaming.Messaging",
  "Gloaming.Messaging.EntityFrameworkCore",
].sort();

export interface Archive {
  file: string;
  sha256: string;
}

export interface PackageSet {
  schemaVersion: 1;
  kind: "local" | "release";
  version: string;
  feed: string;
  repository: string;
  source: { revision: string; sha256: string; files: number; clean: boolean };
  packages: string[];
  archives: Archive[];
  symbols: Archive[];
}

export function packageVersion(value: string): string {
  assert(
    /^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$/.test(
      value,
    ),
    "Use a three-part SemVer version without build metadata.",
  );
  const suffix = value.includes("-")
    ? value.slice(value.indexOf("-") + 1)
    : undefined;
  if (suffix)
    for (const part of suffix.split("."))
      assert(
        !/^0\d+$/.test(part),
        "Numeric prerelease identifiers cannot have leading zeroes.",
      );
  assert.equal(
    value,
    value.toLowerCase(),
    "Use lowercase versions to retain one NuGet identity.",
  );
  return value;
}

export function archiveHash(file: string): string {
  return createHash("sha256").update(readFileSync(file)).digest("hex");
}

// Source identity includes dirty inputs for development snapshots. A release additionally
// requires a clean tree. Build products and retained artifacts are ignored Git inputs.
export function sourceIdentity(root: string, paths: string[]) {
  const sourceHash = createHash("sha256");
  const files = [...new Set(paths)]
    .sort()
    .filter((path) => existsSync(join(root, path)));
  for (const path of files)
    sourceHash.update(path + "\0" + archiveHash(join(root, path)) + "\n");
  return { sha256: sourceHash.digest("hex"), files: files.length };
}

export function readPackageSet(
  file: string,
  expectedPackages?: readonly string[],
): PackageSet {
  const manifest = JSON.parse(readFileSync(file, "utf8")) as PackageSet;
  assert.equal(
    manifest.schemaVersion,
    1,
    "Expected a versioned package-set manifest.",
  );
  packageVersion(manifest.version);
  assert(
    ["local", "release"].includes(manifest.kind),
    "Unknown package-set kind.",
  );
  assert.equal(
    basename(file),
    `gloaming.${manifest.version}.json`,
    "Wrong manifest filename.",
  );
  assert.equal(
    manifest.repository,
    repositoryUrl,
    "Wrong canonical repository.",
  );
  assert.match(
    manifest.source.revision,
    /^[0-9a-f]{40}$/,
    "Record the full source revision.",
  );
  assert.match(manifest.source.sha256, /^[0-9a-f]{64}$/);
  assert(Number.isInteger(manifest.source.files) && manifest.source.files > 0);
  assert.equal(typeof manifest.source.clean, "boolean");
  assert(Array.isArray(manifest.packages) && manifest.packages.length > 0);
  assert.equal(
    new Set(manifest.packages.map((id) => id.toLowerCase())).size,
    manifest.packages.length,
    "Duplicate package ID.",
  );
  for (const id of manifest.packages)
    assert.match(id, /^Gloaming\.[A-Za-z0-9.]+$/, "Invalid package ID.");
  if (expectedPackages)
    assert.deepEqual(
      [...manifest.packages].sort(),
      [...expectedPackages].sort(),
      "Wrong package inventory.",
    );
  if (manifest.kind === "release") {
    assert.equal(
      manifest.source.clean,
      true,
      "Release inputs must be clean and committed.",
    );
    assert(
      !manifest.version.includes("-local."),
      "A local snapshot is not a hosted release.",
    );
  }

  // Resolve from the manifest location so the retained set can move between jobs/hosts.
  const feed = dirname(resolve(file));
  for (const [entries, extension] of [
    [manifest.archives, "nupkg"],
    [manifest.symbols, "snupkg"],
  ] as const) {
    assert(Array.isArray(entries), `Missing ${extension} inventory.`);
    assert.deepEqual(
      entries.map((entry) => entry.file).sort(),
      manifest.packages
        .map((id) => `${id}.${manifest.version}.${extension}`)
        .sort(),
      `Wrong ${extension} inventory.`,
    );
    for (const entry of entries) {
      assert.equal(
        basename(entry.file),
        entry.file,
        "Archive path must be a filename.",
      );
      assert.match(entry.sha256, /^[0-9a-f]{64}$/);
      assert.equal(
        archiveHash(join(feed, entry.file)),
        entry.sha256,
        `Archive hash mismatch: ${entry.file}`,
      );
    }
  }
  assert.deepEqual(
    readdirSync(feed)
      .filter(
        (name) =>
          name.endsWith(`.${manifest.version}.nupkg`) ||
          name.endsWith(`.${manifest.version}.snupkg`),
      )
      .sort(),
    [...manifest.archives, ...manifest.symbols]
      .map((entry) => entry.file)
      .sort(),
    "The archive directory must contain exactly the selected set.",
  );
  return { ...manifest, feed };
}

export interface VerificationReceipt {
  status: string;
  version: string;
  kind: string;
  packageSetSha256: string;
  source: { revision: string; sha256: string };
  profiles: string[];
  packages: { id: string; version: string; sha256: string }[];
}

export function verifiedPublication(
  manifestFile: string,
  verificationFile: string,
) {
  const selected = readPackageSet(manifestFile);
  assert.equal(
    selected.kind,
    "release",
    "Never publish a development snapshot.",
  );
  const verification = JSON.parse(
    readFileSync(verificationFile, "utf8"),
  ) as VerificationReceipt;
  assert.equal(
    verification.status,
    "passed",
    "Package verification did not pass.",
  );
  assert.equal(verification.kind, "release");
  assert.equal(verification.version, selected.version);
  assert.equal(
    verification.packageSetSha256,
    archiveHash(manifestFile),
    "Verification must identify the exact selected manifest.",
  );
  assert.equal(verification.source.revision, selected.source.revision);
  assert.equal(verification.source.sha256, selected.source.sha256);
  assert(
    verification.profiles.includes("agent-persistence") &&
      verification.profiles.includes("native-workflows") &&
      verification.profiles.includes("all-packages"),
    "Require the complete package-adoption verification.",
  );
  assert.deepEqual(
    verification.packages
      .map((item) => [item.id, item.version, item.sha256])
      .sort(),
    selected.archives
      .map((item) => [
        item.file.slice(0, -`.${selected.version}.nupkg`.length),
        selected.version,
        item.sha256,
      ])
      .sort(),
    "Verify every upload archive.",
  );
  return selected;
}
