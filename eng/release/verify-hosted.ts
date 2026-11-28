import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import {
  copyFileSync,
  mkdirSync,
  mkdtempSync,
  readFileSync,
  readdirSync,
  writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { parseArgs } from "node:util";
import { isolateConsumerBuild } from "./package-proof.ts";
import {
  archiveHash,
  nugetSource,
  readPackageSet,
  umbrinePackages,
  umbrineRoots,
} from "./release-set.ts";

const { values } = parseArgs({
  options: {
    manifest: { type: "string" },
    output: { type: "string" },
    "wait-seconds": { type: "string" },
  },
  allowPositionals: false,
});
assert(
  values.manifest,
  "Usage: node eng/release/verify-hosted.ts --manifest FILE [--output DIRECTORY]",
);
const selected = readPackageSet(resolve(values.manifest));
assert.equal(
  selected.kind,
  "release",
  "Hosted acceptance requires an explicit release package set.",
);
const waitSeconds = Number(values["wait-seconds"] ?? "600");
assert(
  Number.isInteger(waitSeconds) && waitSeconds >= 0 && waitSeconds <= 1800,
  "Hosted indexing wait must be 0..1800 seconds.",
);
const deadline = Date.now() + waitSeconds * 1000;
while (true) {
  const missing = (
    await Promise.all(
      umbrinePackages.map(async (id) => {
        const response = await fetch(
          `https://api.nuget.org/v3-flatcontainer/${id.toLowerCase()}/index.json`,
          { signal: AbortSignal.timeout(30_000), cache: "no-store" },
        );
        assert(
          response.ok || response.status === 404,
          `Hosted index failed: ${id} (${response.status})`,
        );
        const versions = response.ok
          ? ((await response.json()) as { versions: string[] }).versions
          : [];
        return versions.includes(selected.version) ? undefined : id;
      }),
    )
  ).filter(Boolean);
  if (missing.length === 0) break;
  assert(
    Date.now() < deadline,
    `Hosted indexing incomplete: ${missing.join(", ")}`,
  );
  console.log(
    `Waiting for nuget.org indexing: ${missing.length} packages remain.`,
  );
  await new Promise((done) =>
    setTimeout(done, Math.min(10_000, deadline - Date.now())),
  );
}
const directory = values.output
  ? resolve(values.output)
  : mkdtempSync(join(tmpdir(), "gloaming-hosted-proof-"));
mkdirSync(directory, { recursive: true });
assert.equal(
  readdirSync(directory).length,
  0,
  "Hosted proof requires an empty output directory.",
);
isolateConsumerBuild(directory);
const dotnet = process.env.DOTNET_HOST_PATH ?? "dotnet";
let logNumber = 0;
function run(args: string[], env = process.env): void {
  const result = spawnSync(dotnet, args, {
    cwd: directory,
    env,
    encoding: "utf8",
    maxBuffer: 20 * 1024 * 1024,
    timeout: 600_000,
  });
  const log = join(directory, `${++logNumber}-${args[0]}.log`);
  writeFileSync(log, (result.stdout ?? "") + (result.stderr ?? ""));
  assert(
    !result.error && result.status === 0,
    `Hosted verification failed; inspect ${log}`,
  );
}
writeFileSync(
  join(directory, "NuGet.Config"),
  `<configuration><packageSources><clear/><add key="nuget.org" value="${nugetSource}"/></packageSources><fallbackPackageFolders><clear/></fallbackPackageFolders></configuration>`,
);
copyFileSync(
  new URL("../../global.json", import.meta.url),
  join(directory, "global.json"),
);
writeFileSync(
  join(directory, "Consumer.csproj"),
  `<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><TreatWarningsAsErrors>true</TreatWarningsAsErrors><RestorePackagesWithLockFile>true</RestorePackagesWithLockFile></PropertyGroup><ItemGroup>${umbrineRoots.map((id) => `<PackageReference Include="${id}" Version="[${selected.version}]"/>`).join("")}</ItemGroup></Project>`,
);
for (const [from, to] of [
  [new URL("./consumers/NativeWorkflows.cs", import.meta.url), "Program.cs"],
  [
    new URL(
      "../../src/Gloaming.Agents/tests/Fixtures/ReviewedAgent/ReviewedAgentJourney.cs",
      import.meta.url,
    ),
    "ReviewedAgentJourney.cs",
  ],
] as const)
  copyFileSync(from, join(directory, to));

interface Assets {
  packageFolders: Record<string, unknown>;
  libraries: Record<string, { type: string; path: string }>;
  project: {
    restore: {
      frameworks: Record<
        string,
        { projectReferences: Record<string, unknown> }
      >;
    };
  };
}
let assets!: Assets;
let runtimeEnv = process.env;
const restores: object[] = [];
for (const attempt of ["first", "locked"] as const) {
  const cache = join(directory, `${attempt}-packages`);
  assert(
    !readdirSync(directory).includes(`${attempt}-packages`),
    "Start with an empty package cache.",
  );
  runtimeEnv = {
    ...process.env,
    NUGET_PACKAGES: cache,
    NUGET_HTTP_CACHE_PATH: join(directory, `${attempt}-http`),
  };
  run(
    [
      "restore",
      "Consumer.csproj",
      "--configfile",
      join(directory, "NuGet.Config"),
      "--no-http-cache",
      "--nologo",
      ...(attempt === "locked" ? ["--locked-mode"] : []),
    ],
    runtimeEnv,
  );
  assets = JSON.parse(
    readFileSync(join(directory, "obj/project.assets.json"), "utf8"),
  ) as Assets;
  assert.deepEqual(
    Object.keys(assets.packageFolders).map((path) => resolve(path)),
    [cache],
    "No shared or fallback package cache.",
  );
  for (const framework of Object.values(assets.project.restore.frameworks))
    assert.deepEqual(
      framework.projectReferences,
      {},
      "No source project references.",
    );
  for (const [name, library] of Object.entries(assets.libraries)) {
    assert.equal(library.type, "package", `No source dependency: ${name}`);
    const metadata = JSON.parse(
      readFileSync(join(cache, library.path, ".nupkg.metadata"), "utf8"),
    ) as { source: string };
    assert.equal(
      metadata.source,
      nugetSource,
      `No local feed fallback: ${name}`,
    );
  }
  const closure = Object.keys(assets.libraries).filter((name) =>
    name.startsWith("Gloaming."),
  );
  assert.deepEqual(
    closure.map((name) => name.split("/")[0]!).sort(),
    umbrinePackages,
    "Verify the reviewed Umbrine dependency closure.",
  );
  for (const id of umbrineRoots)
    assert(
      closure.includes(`${id}/${selected.version}`),
      `Missing selected root: ${id}`,
    );
  for (const name of closure) {
    const [id, version] = name.split("/");
    assert.equal(
      version,
      selected.version,
      "Resolve one reviewed package train.",
    );
    assert(
      selected.packages.includes(id!),
      `Unexpected hosted dependency: ${name}`,
    );
  }
  restores.push({ attempt, cache, packages: closure });
}
run(
  [
    "run",
    "--project",
    "Consumer.csproj",
    "--configuration",
    "Release",
    "--no-restore",
    "--nologo",
  ],
  runtimeEnv,
);

// Repository signing may change the ZIP bytes. Verify native signatures and compare
// actual package entries to the upload archives, excluding only the signing entry.
writeFileSync(
  join(directory, "extract.proj"),
  '<Project><Target Name="Extract"><Unzip SourceFiles="$(Archive)" DestinationFolder="$(Destination)" /></Target></Project>',
);
function contents(path: string, prefix = ""): Record<string, string> {
  const entries: Record<string, string> = {};
  for (const item of readdirSync(path, { withFileTypes: true })) {
    const key = prefix + item.name;
    if (item.isDirectory())
      Object.assign(entries, contents(join(path, item.name), key + "/"));
    else if (key !== ".signature.p7s")
      entries[key] = archiveHash(join(path, item.name));
  }
  return entries;
}
const hostedPackages: object[] = [];
for (const [name, library] of Object.entries(assets.libraries).filter(
  ([name]) => name.startsWith("Gloaming."),
)) {
  const [id] = name.split("/");
  const downloaded = join(
    runtimeEnv.NUGET_PACKAGES!,
    library.path,
    `${id!.toLowerCase()}.${selected.version}.nupkg`,
  );
  run(["nuget", "verify", downloaded, "--all"]);
  const uploaded = selected.archives.find(
    (entry) => entry.file === `${id}.${selected.version}.nupkg`,
  )!;
  for (const [origin, archive] of [
    ["uploaded", join(selected.feed, uploaded.file)],
    ["hosted", downloaded],
  ])
    run([
      "msbuild",
      "extract.proj",
      "-t:Extract",
      `-p:Archive=${archive}`,
      `-p:Destination=${join(directory, origin!, id!)}`,
      "-nologo",
    ]);
  assert.deepEqual(
    contents(join(directory, "hosted", id!)),
    contents(join(directory, "uploaded", id!)),
    `Hosted package content differs: ${id}`,
  );
  hostedPackages.push({
    id,
    version: selected.version,
    uploadSha256: uploaded.sha256,
    hostedSha256: archiveHash(downloaded),
    signatureVerification: "dotnet nuget verify --all passed",
    contentsMatch: true,
  });
}
writeFileSync(
  join(directory, "hosted-verification.json"),
  JSON.stringify(
    {
      version: selected.version,
      source: selected.source,
      repository: selected.repository,
      verifiedAt: new Date().toISOString(),
      sourceFeed: nugetSource,
      restores,
      packages: hostedPackages,
    },
    null,
    2,
  ) + "\n",
  { flag: "wx" },
);
console.log(
  `PASS hosted package verification: ${join(directory, "hosted-verification.json")}`,
);
