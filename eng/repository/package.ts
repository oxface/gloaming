// Packs every shipping package and checks the result: `npm run package`, which CI runs on every
// validated head and the release workflow runs on the release tag. It packs into
// .artifacts/packages, requires exactly each src/Gloaming.<Family>/Gloaming.<Package> package and
// its symbols at the committed version (and, with CI_RELEASE_VERSION set, that version), runs
// the PackageSmoke consumer against those archives and a disposable PostgreSQL container on
// Docker, and copies the archives to CI_PACKAGES_DIR when that is set.
import { execFileSync, spawnSync } from "node:child_process";
import { cpSync, globSync, mkdtempSync, readdirSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { basename, join, resolve } from "node:path";
import { postgres } from "./images.ts";

// The archives the release publishes: one package and its symbols for each
// src/Gloaming.<Family>/Gloaming.<Package>/Gloaming.<Package>.csproj under `root`. A published
// package ID cannot be deleted, so a pack that produces anything else fails.
export function unexpectedPackages(
  root: string,
  version: string,
  packed: string[],
): { missing: string[]; extra: string[] } {
  const expected = new Set(
    globSync("src/Gloaming.*/Gloaming.*/Gloaming.*.csproj", {
      cwd: root,
    }).flatMap((project) => {
      const id = basename(project, ".csproj");
      return [`${id}.${version}.nupkg`, `${id}.${version}.snupkg`];
    }),
  );
  return {
    missing: [...expected].filter((file) => !packed.includes(file)).sort(),
    extra: packed.filter((file) => !expected.has(file)).sort(),
  };
}

if (import.meta.main) {
  try {
    main();
  } catch (error) {
    console.error(error instanceof Error ? error.message : error);
    process.exitCode = 1;
  }
}

function main() {
  const root = resolve(import.meta.dirname, "../..");
  const output = resolve(root, ".artifacts/packages");
  const read = (command: string, args: string[]) =>
    execFileSync(command, args, { cwd: root, encoding: "utf8" }).trim();
  const run = (command: string, args: string[], env = process.env) => {
    const result = spawnSync(command, args, {
      cwd: root,
      stdio: "inherit",
      env,
    });
    if (result.error) throw result.error;
    if (result.status !== 0)
      throw new Error(
        `${command} ${args[0]} exited with status ${result.status}.`,
      );
  };

  const version = read("dotnet", [
    "msbuild",
    "src/Version.props",
    "-getProperty:VersionPrefix",
    "-nologo",
  ]);
  const release = process.env.CI_RELEASE_VERSION;
  if (release && release !== version)
    throw new Error(
      `The committed version ${version} is not the release version ${release}.`,
    );

  rmSync(output, { recursive: true, force: true });
  run("dotnet", ["pack", "@eng/release/pack.rsp", "--output", output]);
  const { missing, extra } = unexpectedPackages(
    root,
    version,
    readdirSync(output),
  );
  if (missing.length > 0 || extra.length > 0)
    throw new Error(
      "The pack must produce exactly each src/Gloaming.*/Gloaming.* package and its symbols." +
        missing.map((file) => `\n  missing ${file}`).join("") +
        extra.map((file) => `\n  unexpected ${file}`).join(""),
    );

  const packages = mkdtempSync(join(tmpdir(), "gloaming-package-smoke-"));
  const container = read("docker", [
    "run",
    "--detach",
    "--rm",
    "--env=POSTGRES_PASSWORD=postgres",
    "--publish=127.0.0.1::5432",
    postgres,
  ]);
  try {
    // The image's first start initializes the cluster on a server without TCP, then restarts.
    const ready = () =>
      spawnSync("docker", [
        "exec",
        container,
        "pg_isready",
        "--host=127.0.0.1",
        "--username=postgres",
      ]).status === 0;
    for (let attempt = 1; !ready(); attempt++) {
      if (attempt === 60)
        throw new Error(
          "PostgreSQL did not accept connections within 60 seconds.",
        );
      execFileSync("sleep", ["1"]);
    }
    const port = read("docker", ["port", container, "5432/tcp"])
      .split(":")
      .at(-1);
    run(
      "dotnet",
      [
        "run",
        "--project=tests/PackageSmoke/PackageSmoke.csproj",
        "--configuration=Release",
        `-p:GloamingPackageVersion=${version}`,
      ],
      {
        ...process.env,
        GLOAMING_PACKAGE_TEST_CONNECTION_STRING: `Host=127.0.0.1;Port=${port};Database=postgres;Username=postgres;Password=postgres;Pooling=false`,
        // A fresh global packages folder: no package can come from an earlier restore.
        NUGET_PACKAGES: packages,
      },
    );
  } finally {
    spawnSync("docker", ["stop", container], { stdio: "ignore" });
    rmSync(packages, { recursive: true, force: true });
  }

  if (process.env.CI_PACKAGES_DIR)
    cpSync(output, process.env.CI_PACKAGES_DIR, { recursive: true });
}
