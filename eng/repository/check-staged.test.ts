import "./git-fixture.ts";
import assert from "node:assert/strict";
import { execFileSync, spawnSync } from "node:child_process";
import {
  chmodSync,
  existsSync,
  mkdirSync,
  mkdtempSync,
  readFileSync,
  rmSync,
  symlinkSync,
  writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { test } from "node:test";

const tools = import.meta.dirname;
const source = resolve(tools, "../..");
const dotnet = !spawnSync("dotnet", ["--version"]).error;

// A fixture repository whose repository check is the real reference checker, so the
// staged-snapshot runner is exercised without re-running this suite inside it.
function repository(
  files: Record<string, string>,
  run: (root: string, write: (path: string, text: string) => void) => void,
) {
  const root = mkdtempSync(join(tmpdir(), "gloaming-staged-fixture-"));
  const write = (path: string, text: string) => {
    mkdirSync(dirname(join(root, path)), { recursive: true });
    writeFileSync(join(root, path), text);
  };
  try {
    execFileSync(
      "git",
      ["init", "--quiet", "--initial-branch=main", "--template="],
      {
        cwd: root,
      },
    );
    for (const file of ["check-references.ts", "references.ts"])
      write(`eng/repository/${file}`, readFileSync(join(tools, file), "utf8"));
    write(
      "eng/repository/package.json",
      JSON.stringify({
        type: "module",
        scripts: { check: "node check-references.ts" },
      }),
    );
    for (const [path, text] of Object.entries(files)) write(path, text);
    git(root, "add", "--all");
    git(
      root,
      "-c",
      "user.name=Owner",
      "-c",
      "user.email=owner@example.test",
      "commit",
      "--quiet",
      "--message=fixture",
    );
    run(root, write);
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
}

function git(root: string, ...args: string[]) {
  return execFileSync(
    "git",
    [
      "-C",
      root,
      "-c",
      `core.hooksPath=${join(root, ".git/no-hooks")}`,
      "-c",
      "commit.gpgSign=false",
      ...args,
    ],
    { encoding: "utf8" },
  );
}

// Runs the hook entry point as Git invokes it: from the work tree root with the
// committing repository's GIT_DIR and GIT_INDEX_FILE.
function checkStaged(root: string, env: NodeJS.ProcessEnv = {}) {
  const state = () => ({
    config: readFileSync(join(root, ".git/config"), "utf8"),
    index: git(root, "ls-files", "--stage"),
    worktree: git(root, "diff"),
    status: git(root, "status", "--porcelain", "--untracked-files=all"),
  });
  const before = state();
  const result = spawnSync(process.execPath, [join(tools, "check-staged.ts")], {
    cwd: root,
    encoding: "utf8",
    env: {
      ...process.env,
      ...env,
      GIT_DIR: join(root, ".git"),
      GIT_INDEX_FILE: join(root, ".git/index"),
    },
  });
  assert.deepEqual(state(), before);
  return { status: result.status, output: result.stdout + result.stderr };
}

test("judges staged Markdown references, not the working tree", () => {
  repository(
    { "README.md": "# Fixture\n", "docs/target.md": "" },
    (root, write) => {
      write("docs/guide.md", "[target](missing.md)\n");
      git(root, "add", "docs/guide.md");
      write("docs/guide.md", "[target](target.md)\n");
      const broken = checkStaged(root);
      assert.equal(broken.status, 1, broken.output);
      assert.match(broken.output, /check-staged: repository checks/);
      assert.match(
        broken.output,
        /docs\/guide\.md:1: missing\.md: target does not exist/,
      );

      git(root, "add", "docs/guide.md");
      write("docs/guide.md", "[target](missing.md)\n");
      const fixed = checkStaged(root);
      assert.equal(fixed.status, 0, fixed.output);
      assert.match(fixed.output, /0 broken references/);
    },
  );
});

test("a staged deletion runs the reference check", () => {
  repository(
    { "README.md": "[target](target.md)\n", "target.md": "" },
    (root) => {
      git(root, "rm", "--quiet", "--cached", "target.md");
      const result = checkStaged(root);
      assert.equal(result.status, 1, result.output);
      assert.match(
        result.output,
        /README\.md:1: target\.md: target does not exist/,
      );
    },
  );
});

test("a staged rename checks references to the removed path", () => {
  repository(
    { "README.md": "[target](target.md)\n", "target.md": "" },
    (root) => {
      git(root, "mv", "target.md", "target.txt");
      const result = checkStaged(root);
      assert.equal(result.status, 1, result.output);
      assert.match(
        result.output,
        /README\.md:1: target\.md: target does not exist/,
      );
    },
  );
});

test("a staged type change runs the reference check", () => {
  repository(
    { "README.md": "[guide](docs/guide.md)\n", "docs/guide.md": "" },
    (root) => {
      // A file replaced by a symlink is a type change (`T`), not a modification.
      // The link dangles, so the expected diagnostic is on the referencing file and
      // does not depend on whether the checker reads linked sources.
      rmSync(join(root, "docs/guide.md"));
      symlinkSync("missing.md", join(root, "docs/guide.md"));
      git(root, "add", "docs/guide.md");
      assert.equal(
        git(root, "diff", "--cached", "--name-status"),
        "T\tdocs/guide.md\n",
      );
      const result = checkStaged(root);
      assert.equal(result.status, 1, result.output);
      assert.match(result.output, /check-staged: repository checks/);
      assert.match(
        result.output,
        /README\.md:1: docs\/guide\.md: target does not exist/,
      );
    },
  );
});

test("unselected or empty staged changes run no check", () => {
  repository({ "README.md": "# Fixture\n" }, (root, write) => {
    assert.match(checkStaged(root).output, /nothing staged/);
    write("notes.txt", "text\n");
    git(root, "add", "notes.txt");
    const result = checkStaged(root);
    assert.equal(result.status, 0, result.output);
    assert.match(result.output, /no staged file selects a check/);
  });
});

test("scratch commits do not execute user or template Git hooks", () => {
  const home = mkdtempSync(join(tmpdir(), "gloaming-hook-home-"));
  try {
    const hooks = join(home, "template/hooks");
    mkdirSync(hooks, { recursive: true });
    for (const name of [
      "post-index-change",
      "prepare-commit-msg",
      "post-commit",
    ]) {
      const hook = join(hooks, name);
      writeFileSync(hook, '#!/bin/sh\nprintf fired >> "$HOME/hook-fired"\n');
      chmodSync(hook, 0o755);
    }
    for (const setting of ["core.hooksPath", "init.templateDir"]) {
      const [section, key] = setting.split(".");
      writeFileSync(
        join(home, ".gitconfig"),
        `[${section}]\n${key} = ${JSON.stringify(setting === "core.hooksPath" ? hooks : dirname(hooks))}\n`,
      );
      repository({ "README.md": "# Fixture\n" }, (root, write) => {
        write("README.md", "# Staged\n");
        git(root, "add", "README.md");
        const result = checkStaged(root, { HOME: home, XDG_CONFIG_HOME: home });
        assert.equal(result.status, 0, result.output);
        assert.equal(existsSync(join(home, "hook-fired")), false, setting);
      });
    }
  } finally {
    rmSync(home, { recursive: true, force: true });
  }
});

test(
  "removing formatter policy checks newly exposed staged sources",
  { skip: !dotnet && "dotnet is not installed" },
  () => {
    repository(
      {
        ".config/dotnet-tools.json": readFileSync(
          join(source, ".config/dotnet-tools.json"),
          "utf8",
        ),
        "global.json": readFileSync(join(source, "global.json"), "utf8"),
        ".csharpierignore": "Fixture.cs\n",
        "Fixture.cs": "public   class Fixture{}\n",
      },
      (root) => {
        git(root, "rm", "--quiet", "--cached", ".csharpierignore");
        const result = checkStaged(root);
        assert.equal(result.status, 1, result.output);
        assert.match(result.output, /check-staged: CSharpier/);
      },
    );
  },
);

test(
  "judges staged C# formatting, not the working tree",
  { skip: !dotnet && "dotnet is not installed" },
  () => {
    repository(
      {
        ".config/dotnet-tools.json": readFileSync(
          join(source, ".config/dotnet-tools.json"),
          "utf8",
        ),
        "global.json": readFileSync(join(source, "global.json"), "utf8"),
      },
      (root, write) => {
        const formatted = "public class Fixture { }\n";
        const unformatted = "public   class Fixture{}\n";
        write("Fixture.cs", unformatted);
        git(root, "add", "Fixture.cs");
        write("Fixture.cs", formatted);
        const broken = checkStaged(root);
        assert.equal(broken.status, 1, broken.output);
        assert.match(broken.output, /check-staged: CSharpier/);
        assert.doesNotMatch(broken.output, /repository checks/);

        git(root, "add", "Fixture.cs");
        write("Fixture.cs", unformatted);
        const fixed = checkStaged(root);
        assert.equal(fixed.status, 0, fixed.output);
      },
    );
  },
);
