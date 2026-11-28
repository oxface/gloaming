import { fileURLToPath } from "node:url";
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import {
  cpSync,
  mkdirSync,
  mkdtempSync,
  readFileSync,
  rmSync,
  writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { basename, join } from "node:path";
import test from "node:test";
import { libraryPackages } from "./packages.ts";
import { isolateConsumerBuild, preparePackageProof } from "./package-proof.ts";
import {
  archiveHash,
  packageVersion,
  readPackageSet,
  repositoryUrl,
  sourceIdentity,
  umbrinePackages,
  umbrineRoots,
  verifiedPublication,
  type PackageSet,
} from "./release-set.ts";

test("publication accepts only the exact complete package-set verification", () => {
  const f = fixture();
  try {
    const file = join(f.directory, "verification.json");
    const receipt = {
      status: "passed",
      kind: "release",
      version: f.manifest.version,
      packageSetSha256: archiveHash(f.file),
      source: { ...f.manifest.source },
      profiles: ["agent-persistence", "native-workflows", "all-packages"],
      packages: [
        {
          id: f.id,
          version: f.manifest.version,
          sha256: f.manifest.archives[0]!.sha256,
        },
      ],
    };
    const save = (value: unknown) => writeFileSync(file, JSON.stringify(value));
    save(receipt);
    assert.equal(verifiedPublication(f.file, file).version, f.manifest.version);
    for (const change of [
      { status: "failed" },
      { kind: "local" },
      { version: "2.0.0" },
      { packageSetSha256: "0".repeat(64) },
      { profiles: ["all-packages"] },
      { packages: [] },
      { source: { ...receipt.source, revision: "b".repeat(40) } },
      { source: { ...receipt.source, sha256: "0".repeat(64) } },
      { packages: [{ ...receipt.packages[0], sha256: "0".repeat(64) }] },
    ]) {
      save({ ...receipt, ...change });
      assert.throws(() => verifiedPublication(f.file, file));
    }
    save(receipt);
    f.manifest.source.files++;
    f.save();
    assert.throws(
      () => verifiedPublication(f.file, file),
      /exact selected manifest/,
    );
  } finally {
    rmSync(f.directory, { recursive: true, force: true });
  }
});

test("versions retain one normalized NuGet identity without build metadata", () => {
  for (const value of ["1.0.0", "1.0.0-rc.1", "2.10.3-alpha-beta.0"])
    assert.equal(packageVersion(value), value);
  for (const value of [
    "1.0",
    "01.0.0",
    "1.0.0+new",
    "1.0.0-rc.01",
    "1.0.0-a-b.01",
    "1.0.0-RC.1",
    " 1.0.0",
    "1.0.0-",
  ])
    assert.throws(() => packageVersion(value), value);
});

function fixture() {
  const directory = mkdtempSync(join(tmpdir(), "gloaming-release-set-test-"));
  const feed = join(directory, "feed");
  mkdirSync(feed);
  const id = "Gloaming.Example";
  const version = "1.0.0-rc.1";
  const archives = [{ file: `${id}.${version}.nupkg`, sha256: "" }];
  const symbols = [{ file: `${id}.${version}.snupkg`, sha256: "" }];
  for (const entry of [...archives, ...symbols]) {
    writeFileSync(join(feed, entry.file), entry.file);
    entry.sha256 = archiveHash(join(feed, entry.file));
  }
  const manifest: PackageSet = {
    schemaVersion: 1,
    kind: "release",
    version,
    feed,
    repository: repositoryUrl,
    source: {
      revision: "a".repeat(40),
      sha256: "b".repeat(64),
      files: 1,
      clean: true,
    },
    packages: [id],
    archives,
    symbols,
  };
  const file = join(feed, `gloaming.${version}.json`);
  const save = () => writeFileSync(file, JSON.stringify(manifest));
  save();
  return { directory, feed, id, manifest, file, save };
}

test("retained archives are portable and do not depend on a build machine's feed path", () => {
  const f = fixture();
  try {
    const moved = join(f.directory, "moved");
    cpSync(f.feed, moved, { recursive: true });
    const selected = readPackageSet(
      join(moved, `gloaming.${f.manifest.version}.json`),
      [f.id],
    );
    assert.equal(selected.feed, moved);
    assert.deepEqual(selected.archives, f.manifest.archives);
    writeFileSync(
      join(moved, "Gloaming.Example.0.9.0.nupkg"),
      "older snapshot",
    );
    readPackageSet(join(moved, `gloaming.${f.manifest.version}.json`));
  } finally {
    rmSync(f.directory, { recursive: true, force: true });
  }
});

const corruptions: [string, (f: ReturnType<typeof fixture>) => void][] = [
  [
    "modified upload bytes",
    (f) => writeFileSync(join(f.feed, f.manifest.archives[0]!.file), "changed"),
  ],
  ["missing symbols", (f) => rmSync(join(f.feed, f.manifest.symbols[0]!.file))],
  ["duplicate ID", (f) => f.manifest.packages.push(f.id)],
  ["case-aliased ID", (f) => f.manifest.packages.push(f.id.toLowerCase())],
  ["wrong inventory", (f) => f.manifest.packages.push("Gloaming.Missing")],
  [
    "untracked release inputs",
    (f) => {
      f.manifest.source.clean = false;
    },
  ],
  [
    "abbreviated revision",
    (f) => {
      f.manifest.source.revision = "abcdef0";
    },
  ],
  [
    "wrong repository",
    (f) => {
      f.manifest.repository = "https://example.test/other";
    },
  ],
  [
    "traversal",
    (f) => {
      f.manifest.archives[0]!.file = "../outside.nupkg";
    },
  ],
  [
    "extra same-version package",
    (f) =>
      writeFileSync(
        join(f.feed, `Gloaming.Other.${f.manifest.version}.nupkg`),
        "other",
      ),
  ],
];
for (const [name, change] of corruptions)
  test(`package sets reject ${name}`, () => {
    const f = fixture();
    try {
      change(f);
      f.save();
      assert.throws(() => readPackageSet(f.file));
    } finally {
      rmSync(f.directory, { recursive: true, force: true });
    }
  });

test("verification of an existing set copies exact archives without invoking pack", () => {
  const f = fixture();
  try {
    const root = join(f.directory, "repo");
    const project = join(root, "src", f.id, f.id);
    mkdirSync(project, { recursive: true });
    writeFileSync(
      join(project, `${f.id}.csproj`),
      '<Project Sdk="Microsoft.NET.Sdk"/>',
    );
    writeFileSync(join(root, "global.json"), '{"sdk":{"version":"10.0.404"}}');
    const scratch = join(f.directory, "proof");
    mkdirSync(scratch);
    const proof = preparePackageProof(
      root,
      scratch,
      () => {
        throw new Error("Existing-set verification must not pack.");
      },
      f.file,
    );
    assert.equal(proof.version, f.manifest.version);
    assert.equal(
      archiveHash(join(proof.feed, f.manifest.archives[0]!.file)),
      f.manifest.archives[0]!.sha256,
    );
  } finally {
    rmSync(f.directory, { recursive: true, force: true });
  }
});

test("source identity changes when input bytes or file inventory change", () => {
  const directory = mkdtempSync(join(tmpdir(), "gloaming-source-hash-"));
  try {
    writeFileSync(join(directory, "a"), "old");
    const before = sourceIdentity(directory, ["a"]);
    writeFileSync(join(directory, "a"), "new");
    assert.notEqual(sourceIdentity(directory, ["a"]).sha256, before.sha256);
    writeFileSync(join(directory, "b"), "new file");
    assert.notEqual(
      sourceIdentity(directory, ["a", "b"]).sha256,
      sourceIdentity(directory, ["a"]).sha256,
    );
  } finally {
    rmSync(directory, { recursive: true, force: true });
  }
});

test("the selected Umbrine roots retain their reviewed 16-package closure", () => {
  assert.equal(umbrineRoots.length, 13);
  assert.equal(umbrinePackages.length, 16);
  assert.equal(new Set(umbrinePackages).size, 16);
  const packages = libraryPackages(
    fileURLToPath(new URL("../..", import.meta.url)),
  );
  const actual = new Set<string>();
  const include = (id: string) => {
    if (actual.has(id)) return;
    actual.add(id);
    const item = packages.find((item) => item.id === id)!;
    for (const match of readFileSync(item.project, "utf8").matchAll(
      /<ProjectReference\s+Include="([^"]+)"/g,
    ))
      include(basename(match[1]!, ".csproj"));
  };
  umbrineRoots.forEach(include);
  assert.deepEqual([...actual].sort(), umbrinePackages);
});

test("consumers retained under the repository do not inherit its central packages or build props", () => {
  const artifacts = fileURLToPath(
    new URL("../../.artifacts/", import.meta.url),
  );
  mkdirSync(artifacts, { recursive: true });
  const directory = mkdtempSync(join(artifacts, "consumer-build-isolation-"));
  try {
    isolateConsumerBuild(directory);
    writeFileSync(
      join(directory, "Consumer.csproj"),
      '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>',
    );
    const result = spawnSync(
      process.env.DOTNET_HOST_PATH ?? "dotnet",
      [
        "msbuild",
        "Consumer.csproj",
        "-getProperty:ManagePackageVersionsCentrally,DirectoryBuildPropsPath,DirectoryBuildTargetsPath,DirectoryPackagesPropsPath",
        "-nologo",
      ],
      { cwd: directory, encoding: "utf8", timeout: 30_000 },
    );
    assert.equal(result.status, 0, result.stderr);
    const actual = (
      JSON.parse(result.stdout) as { Properties: Record<string, string> }
    ).Properties;
    assert.equal(actual.ManagePackageVersionsCentrally, "false");
    assert.equal(
      actual.DirectoryBuildPropsPath,
      join(directory, "Directory.Build.props"),
    );
    assert.equal(
      actual.DirectoryBuildTargetsPath,
      join(directory, "Directory.Build.targets"),
    );
    assert.equal(
      actual.DirectoryPackagesPropsPath,
      join(directory, "Directory.Packages.props"),
    );
  } finally {
    rmSync(directory, { recursive: true, force: true });
  }
});
