import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { existsSync, readdirSync, readFileSync } from "node:fs";
import { basename, dirname, resolve } from "node:path";
import test from "node:test";

const root = resolve(import.meta.dirname, "../..");
const nx = resolve(root, "node_modules/.bin/nx");

// Project-name patterns that select each suite in package.json and the workflows.
const suites = {
  Fast: "*.Tests",
  Library: "*.IntegrationTests",
  System: "*.SystemTests",
};

const solutionProjectPaths = () =>
  [
    ...readFileSync(resolve(root, "Gloaming.slnx"), "utf8").matchAll(
      /<Project\s+Path="([^"]+\.csproj)"/g,
    ),
  ].map(([, path]) => path!.replaceAll("\\", "/"));

// A project's C# sources as [repository-relative path, text], without build output.
const sourceFiles = (projectPath: string) => {
  const directory = dirname(projectPath);
  return readdirSync(resolve(root, directory), {
    recursive: true,
    encoding: "utf8",
  })
    .filter((file) => file.endsWith(".cs") && !/(^|\/)(bin|obj)\//.test(file))
    .map((file): [string, string] => [
      `${directory}/${file}`,
      readFileSync(resolve(root, directory, file), "utf8"),
    ]);
};

const solutionTestProjects = () =>
  solutionProjectPaths()
    .filter((path) =>
      /<IsTestProject>true<\/IsTestProject>/.test(
        readFileSync(resolve(root, path), "utf8"),
      ),
    )
    .map((path) => basename(path, ".csproj"))
    .sort();

const projects = (...args: string[]) =>
  (
    JSON.parse(
      execFileSync(nx, ["show", "projects", "--json", ...args], {
        cwd: root,
        encoding: "utf8",
        env: { ...process.env, NX_DAEMON: "false" },
        timeout: 300_000,
        maxBuffer: 16 * 1024 * 1024,
      }),
    ) as string[]
  ).sort();

// A checkout without the root Nx install skips this case; CI installs it before this check.
test(
  "every solution test project is an Nx test project in exactly one suite",
  { skip: !existsSync(nx) && !process.env.CI && "root Nx is not installed" },
  () => {
    const expected = solutionTestProjects();
    assert(expected.length > 0);
    assert.deepEqual(projects("--with-target=test"), expected);
    const selected = Object.entries(suites).flatMap(([suite, pattern]) => {
      const names = projects("--with-target=test", `--projects=${pattern}`);
      assert(names.length > 0, `${suite} selects no projects`);
      return names;
    });
    assert.deepEqual(selected.sort(), expected);
  },
);

// A family suite is <Family>[Area].<Suite>, with root namespace Gloaming.<Family>[.<Area>].<Suite>
// (Gloaming.Samples.<Sample>.<Suite> for a sample application), so its name shows its owner.
// Root cross-family suites under tests/ name no family.
test("every family suite names its family and declares its root namespace", () => {
  const problems = solutionProjectPaths().flatMap((path) => {
    const owner = /^(?:src\/Gloaming\.([^/]+)|samples\/([^/]+))\//.exec(path);
    const name = basename(path, ".csproj");
    const suite =
      /\.(Tests|IntegrationTests|SystemTests|PerformanceTests)$/.exec(name);
    if (owner === null || suite === null) return [];

    const family = owner[1] ?? owner[2]!;
    const area = new RegExp(`^${family}([A-Z][A-Za-z]*)?\\.${suite[1]}$`).exec(
      name,
    );
    if (area === null) return [`${path}: name it ${family}[Area].${suite[1]}`];

    const rootNamespace = [
      "Gloaming",
      ...(owner[1] === undefined ? ["Samples"] : []),
      family,
      ...(area[1] === undefined ? [] : [area[1]]),
      suite[1],
    ].join(".");
    return sourceFiles(path).flatMap(([file, source]) => {
      const declared = /^namespace ([\w.]+)/m.exec(source)?.[1];
      return declared === undefined ||
        declared === rootNamespace ||
        declared.startsWith(`${rootNamespace}.`)
        ? []
        : [`${file}: ${declared} is outside ${rootNamespace}`];
    });
  });
  assert.deepEqual(problems, []);
});

// ADR 0039: a Fast suite shares at most one PostgreSQL container. xUnit creates a fixture once
// per declaration: once per assembly, class or collection definition. Even when its type is
// already the assembly fixture, a class fixture gets its own instance and container.
test("every Fast suite declares each fixture type once", () => {
  const declaration =
    /\[\s*assembly\s*:\s*(?:Xunit\.)?AssemblyFixture(?:Attribute)?\s*\(\s*typeof\s*\(\s*([\w.]+)\s*\)|\bI(?:Class|Collection)Fixture\s*<\s*([\w.]+)\s*>/g;
  const problems = solutionProjectPaths()
    .filter((path) => basename(path, ".csproj").endsWith(".Tests"))
    .flatMap((path) => {
      const declared = new Map<string, string[]>();
      for (const [file, source] of sourceFiles(path))
        for (const match of source
          .replaceAll(/\/\/.*$/gm, "")
          .matchAll(declaration)) {
          const type = (match[1] ?? match[2]!).split(".").at(-1)!;
          declared.set(type, [...(declared.get(type) ?? []), file]);
        }
      return [...declared]
        .filter(([, files]) => files.length > 1)
        .map(
          ([type, files]) =>
            `${basename(path, ".csproj")}: ${type} is declared ${files.length} times, in ${files.join(", ")}`,
        );
    });
  assert.deepEqual(problems, []);
});

// docs/releases.md: the package changelog leaves out each family's tracked directories other
// than its packages and docs, such as samples, tests and benchmarks.
test("Release Please excludes every family directory that holds no package", () => {
  const config = JSON.parse(
    readFileSync(resolve(root, "release-please-config.json"), "utf8"),
  ) as { packages: Record<string, { "exclude-paths"?: string[] }> };
  const excluded = config.packages["."]?.["exclude-paths"] ?? [];
  const tracked = execFileSync("git", ["ls-files", "-z", "src"], {
    cwd: root,
    encoding: "utf8",
    maxBuffer: 16 * 1024 * 1024,
  }).split("\0");
  const required = new Set(
    tracked.flatMap((file) => {
      const directory = /^src\/Gloaming\.[^/]+\/([^/]+)\//.exec(file);
      return directory === null ||
        directory[1]!.startsWith("Gloaming.") ||
        directory[1] === "docs"
        ? []
        : [directory[0].slice(0, -1)];
    }),
  );
  assert(required.has("src/Gloaming.Messaging/tests"));
  assert.deepEqual(
    [...required].filter((path) => !excluded.includes(path)),
    [],
  );
  assert.deepEqual(
    excluded.filter((path) => !existsSync(resolve(root, path))),
    [],
  );
});
