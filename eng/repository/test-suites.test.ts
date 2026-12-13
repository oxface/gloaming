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

// The pre-commit snapshot has no root Nx install; CI installs it before this check.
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
    const directory = resolve(root, dirname(path));
    return readdirSync(directory, { recursive: true, encoding: "utf8" })
      .filter((file) => file.endsWith(".cs") && !/(^|\/)(bin|obj)\//.test(file))
      .flatMap((file) => {
        const declared = /^namespace ([\w.]+)/m.exec(
          readFileSync(resolve(directory, file), "utf8"),
        )?.[1];
        return declared === undefined ||
          declared === rootNamespace ||
          declared.startsWith(`${rootNamespace}.`)
          ? []
          : [
              `${dirname(path)}/${file}: ${declared} is outside ${rootNamespace}`,
            ];
      });
  });
  assert.deepEqual(problems, []);
});
