import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { existsSync, readFileSync } from "node:fs";
import { basename, resolve } from "node:path";
import test from "node:test";

const root = resolve(import.meta.dirname, "../..");
const nx = resolve(root, "node_modules/.bin/nx");

// Project-name patterns that select each suite in package.json and the workflows.
const suites = {
  Fast: "*.Tests",
  Library: "*.IntegrationTests",
  System: "*.SystemTests",
};

const solutionTestProjects = () =>
  [
    ...readFileSync(resolve(root, "Gloaming.slnx"), "utf8").matchAll(
      /<Project\s+Path="([^"]+\.csproj)"/g,
    ),
  ]
    .map(([, path]) => path!.replaceAll("\\", "/"))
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
