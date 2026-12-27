import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { existsSync, readFileSync } from "node:fs";
import { resolve } from "node:path";
import test from "node:test";

const root = resolve(import.meta.dirname, "../..");

// docs/releases.md: the package changelog leaves out each family's tracked directories other
// than its packages and docs, such as samples and tests.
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
