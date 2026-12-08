import "./git-fixture.ts";
import assert from "node:assert/strict";
import { execFileSync, spawnSync } from "node:child_process";
import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";

// Every test file that creates a temporary Git repository, including this one, must
// import ./git-fixture.ts.
const fixtureTests = [
  "check-staged.test.ts",
  "references.test.ts",
  "release-version-only.test.ts",
];

test("Git fixture tests leave the repository that runs a hook untouched", () => {
  const sentinel = mkdtempSync(join(tmpdir(), "gloaming-hook-sentinel-"));
  try {
    const git = (...args: string[]) =>
      execFileSync(
        "git",
        [
          "-C",
          sentinel,
          "-c",
          `core.hooksPath=${join(sentinel, ".git/no-hooks")}`,
          "-c",
          "commit.gpgSign=false",
          ...args,
        ],
        {
          encoding: "utf8",
        },
      ).trim();
    git("init", "--quiet", "--initial-branch=main", "--template=");
    git(
      "-c",
      "user.name=Owner",
      "-c",
      "user.email=owner@example.test",
      "commit",
      "--quiet",
      "--allow-empty",
      "-m",
      "sentinel",
    );
    const config = readFileSync(join(sentinel, ".git/config"), "utf8");
    const head = git("rev-parse", "HEAD");

    // A pre-commit hook runs with these variables pointing at the committing repository.
    const run = spawnSync(process.execPath, ["--test", ...fixtureTests], {
      cwd: import.meta.dirname,
      encoding: "utf8",
      env: {
        ...Object.fromEntries(
          // A nested test runner that inherits the parent's context reports nothing.
          Object.entries(process.env).filter(
            ([name]) => name !== "NODE_TEST_CONTEXT",
          ),
        ),
        GIT_DIR: join(sentinel, ".git"),
        GIT_INDEX_FILE: join(sentinel, ".git/index"),
      },
    });

    assert.equal(run.status, 0, run.stdout + run.stderr);
    assert.match(run.stdout, /^ℹ pass [1-9]/m);
    assert.match(run.stdout, /^ℹ fail 0$/m);
    assert.equal(readFileSync(join(sentinel, ".git/config"), "utf8"), config);
    assert.equal(git("rev-parse", "HEAD"), head);
  } finally {
    rmSync(sentinel, { recursive: true, force: true });
  }
});
