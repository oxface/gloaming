import assert from "node:assert/strict";
import { execFileSync, spawnSync } from "node:child_process";
import {
  mkdirSync,
  mkdtempSync,
  rmSync,
  unlinkSync,
  writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { test } from "node:test";
import { checkRepository } from "./references.ts";

// A disposable Git repository holding the files; `tracked` are added to the index.
function repository(
  files: Record<string, string>,
  tracked: string[],
  run: (root: string) => void,
) {
  const root = mkdtempSync(join(tmpdir(), "gloaming-references-"));
  try {
    execFileSync("git", ["init", "--quiet", "--template="], { cwd: root });
    for (const [path, contents] of Object.entries(files)) {
      mkdirSync(dirname(join(root, path)), { recursive: true });
      writeFileSync(join(root, path), contents);
    }
    if (tracked.length)
      execFileSync("git", ["add", "--", ...tracked], { cwd: root });
    run(root);
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
}

test("accepts links, images and definitions that resolve to owned paths", () => {
  repository(
    {
      "docs/guide.md": [
        "[setup](../src/README.md#setup) and [the source](../src/)",
        '![diagram](<images/a picture.svg> "title")',
        "[Unicode](caf%C3%A9.md?view=1#intro) [escaped](escaped\\(name\\).md)",
        "| Table | [cell](new.md) |",
        "| --- | --- |",
        "[read the details][details]",
        "",
        '[details]: ../src/README.md "details"',
        "[section](#anchor) [web](https://example.invalid) [mail](mailto:a@example.invalid)",
      ].join("\n"),
      "src/README.md": "# Setup",
      "docs/images/a picture.svg": "<svg/>",
      "docs/café.md": "",
      "docs/escaped(name).md": "",
      // Untracked but not ignored, as a new file before `git add`.
      "docs/new.md": "",
    },
    ["docs/guide.md", "src/README.md", "docs/images", "docs/café.md"],
    (root) => {
      assert.deepEqual(checkRepository(root), { checked: 7, issues: [] });
    },
  );
});

test("reports broken, deleted, ignored and outside targets with their lines", () => {
  repository(
    {
      ".gitignore": "bin/\n",
      "README.md": [
        "# Guide",
        "",
        "A paragraph with a `code span that",
        "spans lines` before [a missing link](docs/missing.md).",
        "",
        "![an image](docs/missing.png) [deleted](docs/deleted.md)",
        "[build output](bin/out.md) [outside](../outside.md) [absolute](/README.md)",
        "",
        "[definition]: docs/undefined.md",
      ].join("\n"),
      "docs/deleted.md": "",
      "bin/out.md": "",
    },
    ["README.md", "docs/deleted.md"],
    (root) => {
      unlinkSync(join(root, "docs/deleted.md"));
      const issue = (line: number, target: string, reason: string) => ({
        file: "README.md",
        line,
        target,
        reason,
      });
      const missing = "target does not exist";
      const outside = "target must be relative and inside the repository";
      assert.deepEqual(checkRepository(root).issues, [
        issue(4, "docs/missing.md", missing),
        issue(6, "docs/missing.png", missing),
        issue(6, "docs/deleted.md", missing),
        issue(7, "bin/out.md", "target is ignored by Git"),
        issue(7, "../outside.md", outside),
        issue(7, "/README.md", outside),
        issue(9, "docs/undefined.md", missing),
      ]);
    },
  );
});

test("does not read code or HTML comments as links", () => {
  repository(
    {
      "README.md": [
        "```md",
        "[fenced](missing.md)",
        "```",
        "",
        "    [indented](missing.md)",
        "",
        "Inline `[code](missing.md)` and <!-- [comment](missing.md) -->.",
        "",
        "<!--",
        "[block comment](missing.md)",
        "-->",
      ].join("\n"),
    },
    ["README.md"],
    (root) => {
      assert.deepEqual(checkRepository(root), { checked: 0, issues: [] });
    },
  );
});

test("the CLI reports each broken link and fails, from any directory", () => {
  const cli = fileURLToPath(new URL("check-references.ts", import.meta.url));
  repository(
    { "README.md": "[ok](docs/)\n\n[x](missing.md)\n", "docs/a.md": "" },
    ["README.md", "docs/a.md"],
    (root) => {
      const run = spawnSync(process.execPath, [cli], {
        cwd: join(root, "docs"),
        encoding: "utf8",
      });
      assert.equal(run.status, 1);
      assert.equal(
        run.stderr,
        "README.md:3: missing.md: target does not exist\n",
      );
      assert.match(run.stdout, /Checked 2 local Markdown targets\. 1 broken/);

      writeFileSync(join(root, "README.md"), "[ok](docs/a.md)\n");
      const passed = spawnSync(process.execPath, [cli], {
        cwd: root,
        encoding: "utf8",
      });
      assert.equal(passed.status, 0, passed.stderr);
    },
  );
});
