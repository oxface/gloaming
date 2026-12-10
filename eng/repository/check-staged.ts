// Pre-commit checks for exactly the staged snapshot.
// The index is materialized into scratch storage and every check runs there, so partially
// staged files are judged by their staged content. This script writes only that scratch
// storage. The snapshot is not a sandbox: its staged tooling runs with the committer's
// account. Run from the repository root, as Git hooks are.
import { execFileSync, spawnSync } from "node:child_process";
import { existsSync, mkdtempSync, rmSync, symlinkSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import picomatch from "picomatch";

const csharpierInputs = picomatch(
  [
    "**/*.{cs,csx,config,csproj,props,targets,slnx,xml}",
    "**/.csharpierignore",
    "**/.editorconfig",
    ".config/dotnet-tools.json",
  ],
  { dot: true },
);
// Inputs of `npm --prefix eng/repository run check`: its tooling and tests, the workflows
// they verify, the root manifests it format-checks, and every file kind whose local
// references it resolves.
const repositoryInputs = picomatch(
  [
    "eng/repository/**",
    ".github/**",
    "package.json",
    "package-lock.json",
    "nx.json",
    "**/.gitignore",
    "**/*.{md,csproj,props,targets,slnx}",
  ],
  { dot: true },
);

// Reads use the hook's Git environment so a temporary index (`git commit <paths>`) is honored.
const git = (args: string[]) =>
  execFileSync("git", args, { encoding: "utf8", maxBuffer: 64 << 20 });
const nul = (output: string) => output.split("\0").filter(Boolean);

// Checks see no GIT_* variable: a hook's GIT_DIR would redirect them to the real repository.
const isolated = Object.fromEntries(
  Object.entries(process.env).filter(([name]) => !name.startsWith("GIT_")),
);
function run(label: string, cwd: string, command: string, args: string[]) {
  console.log(`check-staged: ${label}`);
  const result = spawnSync(command, args, {
    cwd,
    env: isolated,
    stdio: "inherit",
    shell: process.platform === "win32",
  });
  if (result.error) throw result.error;
  if (result.status !== 0) {
    console.error(`check-staged: ${label} failed`);
    return false;
  }
  return true;
}

const root = git(["rev-parse", "--show-toplevel"]).trim();
// A type change (`T`), such as a file replaced by a symlink, changes the content at its path.
const changed = nul(
  git(["diff", "--cached", "--name-only", "--diff-filter=ACMRT", "-z"]),
);
// Renames remove a source path too. Disable rename detection for this read so both
// removals and renamed-away reference targets select the repository check.
const deleted = nul(
  git([
    "diff",
    "--cached",
    "--no-renames",
    "--name-only",
    "--diff-filter=D",
    "-z",
  ]),
);
const formatCSharp = [...changed, ...deleted].some((path) =>
  csharpierInputs(path),
);
const checkRepository =
  deleted.length > 0 || changed.some((path) => repositoryInputs(path));

if (!formatCSharp && !checkRepository) {
  console.log(
    changed.length
      ? "check-staged: no staged file selects a check"
      : "check-staged: nothing staged",
  );
} else {
  const snapshot = mkdtempSync(join(tmpdir(), "gloaming-staged-"));
  try {
    // Reads the index only; files are written below the snapshot prefix.
    execFileSync("git", ["checkout-index", "--all", `--prefix=${snapshot}/`], {
      cwd: root,
      stdio: "inherit",
    });
    let passed = true;
    if (
      formatCSharp &&
      !run("CSharpier", snapshot, "dotnet", [
        "csharpier",
        "check",
        ".",
        "--include-generated",
      ])
    )
      passed = false;
    if (checkRepository) {
      // Commit the staged index so reference checks treat exactly those paths as owned.
      // Gitlinks have no checked-out content and are left out.
      const indexed = [
        ...new Set(
          nul(git(["ls-files", "--stage", "-z"]))
            .filter((entry) => !entry.startsWith("160000 "))
            .map((entry) => entry.slice(entry.indexOf("\t") + 1)),
        ),
      ];
      // The scratch repository runs no template, user or global hooks: `--template=` copies
      // none, and its local hooks path (a directory that does not exist) overrides any
      // configured one for every later scratch command. `--no-verify` alone would still
      // run post-index-change, prepare-commit-msg and post-commit.
      execFileSync("git", ["init", "--quiet", "--template="], {
        cwd: snapshot,
        env: isolated,
      });
      execFileSync(
        "git",
        ["config", "core.hooksPath", join(snapshot, ".git/no-hooks")],
        { cwd: snapshot, env: isolated },
      );
      execFileSync(
        "git",
        [
          "add",
          "--force",
          "--pathspec-from-file=-",
          "--pathspec-file-nul",
          "--",
        ],
        { cwd: snapshot, env: isolated, input: indexed.join("\0") },
      );
      // Workflow tests read HEAD; a single commit matches a shallow CI checkout.
      execFileSync(
        "git",
        [
          "-c",
          "user.name=check-staged",
          "-c",
          "user.email=check-staged@localhost",
          "-c",
          "commit.gpgSign=false",
          "commit",
          "--quiet",
          "--no-verify",
          "--allow-empty",
          "--message=staged snapshot",
        ],
        { cwd: snapshot, env: isolated },
      );
      const modules = join(root, "eng/repository/node_modules");
      if (existsSync(modules))
        symlinkSync(
          modules,
          join(snapshot, "eng/repository/node_modules"),
          process.platform === "win32" ? "junction" : "dir",
        );
      if (
        !run("repository checks", snapshot, "npm", [
          "--prefix",
          "eng/repository",
          "run",
          "check",
        ])
      )
        passed = false;
    }
    if (!passed) process.exitCode = 1;
  } finally {
    // Recursive removal deletes the node_modules link, not its target.
    rmSync(snapshot, { recursive: true, force: true });
  }
}
