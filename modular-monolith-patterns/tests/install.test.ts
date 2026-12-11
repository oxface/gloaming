import "./git-fixture.ts";
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import {
  chmodSync,
  cpSync,
  existsSync,
  lstatSync,
  mkdirSync,
  mkdtempSync,
  readFileSync,
  readdirSync,
  realpathSync,
  rmSync,
  symlinkSync,
  writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import test, { after, before } from "node:test";
import { pathToFileURL } from "node:url";

const root = resolve(import.meta.dirname, "..");
const packageVersion = (
  JSON.parse(readFileSync(join(root, "package.json"), "utf8")) as {
    version: string;
  }
).version;
const scratch = mkdtempSync(join(tmpdir(), "gloaming-skill-proof-"));
const tools = join(scratch, "tools");
const npm = process.platform === "win32" ? "npm.cmd" : "npm";
let installed: string;
const hash = (text: string) => createHash("sha256").update(text).digest("hex");

function command(executable: string, args: string[], cwd: string) {
  const env = { ...process.env };
  // npm12 exports the parent script's allow-list; it is invalid for this unrelated
  // fixture install, which explicitly disables every lifecycle script.
  delete env.npm_config_allow_scripts;
  delete env.NPM_CONFIG_ALLOW_SCRIPTS;
  const result = spawnSync(executable, args, {
    cwd,
    env,
    encoding: "utf8",
    timeout: 60_000,
  });
  assert(!result.error, result.error?.message);
  return result;
}

before(() => {
  const manifest = process.env.GLOAMING_SKILL_PACK_MANIFEST;
  const packMetadata = () => {
    const packed = command(
      npm,
      ["pack", "--ignore-scripts", "--json", "--pack-destination", scratch],
      root,
    );
    assert.equal(packed.status, 0, packed.stderr);
    return packed.stdout;
  };
  // npm12 keys results by package name; older supported CLIs return an array.
  const [metadata] = Object.values(
    JSON.parse(manifest ? readFileSync(manifest, "utf8") : packMetadata()),
  ) as {
    filename: string;
    files: { path: string }[];
  }[];
  assert(metadata);
  assert.match(metadata.filename, /^[^/\\]+\.tgz$/);
  assert(
    metadata.files.every(
      (item) =>
        item.path.startsWith("dist/") ||
        /^[^/]+\.md$/.test(item.path) ||
        ["package.json", "LICENSE"].includes(item.path),
    ),
  );
  const install = command(
    npm,
    [
      "install",
      "--prefix",
      tools,
      "--ignore-scripts",
      "--offline",
      "--no-audit",
      "--no-fund",
      join(manifest ? dirname(resolve(manifest)) : scratch, metadata.filename),
    ],
    scratch,
  );
  assert.equal(install.status, 0, install.stderr);
  installed = join(tools, "node_modules/@oxface/modular-monolith-patterns");
});

after(() => rmSync(scratch, { recursive: true, force: true }));

function fixture() {
  const project = mkdtempSync(join(scratch, "consumer-"));
  const packageRoot = join(project, "tool");
  cpSync(installed, packageRoot, { recursive: true });
  const target = join(project, ".agents/skills/modular-monolith-patterns");
  const runWith = (node: string[], ...args: string[]) =>
    command(
      process.execPath,
      [...node, join(packageRoot, "dist/cli.js"), ...args],
      project,
    );
  const run = (...args: string[]) => runWith([], ...args);
  return { project, packageRoot, target, run, runWith };
}

test("the packed npm bin installs a self-contained skill without changing the consumer index", () => {
  const f = fixture();
  // The fixture runs no template, user or global hooks (`git add` can run post-index-change).
  assert.equal(
    command("git", ["init", "--quiet", "--template="], f.project).status,
    0,
  );
  assert.equal(
    command(
      "git",
      ["config", "core.hooksPath", join(f.project, ".git/no-hooks")],
      f.project,
    ).status,
    0,
  );
  writeFileSync(join(f.project, "review.txt"), "reviewed content\n");
  assert.equal(command("git", ["add", "review.txt"], f.project).status, 0);
  const before = command(
    "git",
    ["diff", "--cached", "--binary"],
    f.project,
  ).stdout;
  const run = command(
    npm,
    [
      "exec",
      "--offline",
      "--prefix",
      tools,
      "--",
      "modular-monolith-patterns",
      "install",
      "--target",
      f.target,
    ],
    f.project,
  );
  assert.equal(run.status, 0, run.stderr);
  const manifest = JSON.parse(
    readFileSync(join(f.target, ".gloaming-skill.json"), "utf8"),
  ) as {
    version: string;
    source: { revision: string };
    files: Record<string, string>;
  };
  assert.equal(manifest.version, packageVersion);
  for (const [file, digest] of Object.entries(manifest.files)) {
    const content = readFileSync(join(f.target, file), "utf8");
    assert.equal(hash(content), digest);
    for (const [, href] of content.matchAll(/\]\(([^)]+)\)/g)) {
      if (!href || /^[a-z]+:|^#/.test(href)) continue;
      assert(
        existsSync(
          resolve(
            dirname(join(f.target, file)),
            decodeURIComponent(href.split("#")[0]!),
          ),
        ),
        `${file}: ${href}`,
      );
    }
    for (const [, revision] of content.matchAll(
      /https:\/\/github\.com\/oxface\/gloaming\/blob\/([^/]+)\//g,
    ))
      assert.equal(revision, manifest.source.revision);
  }
  assert.equal(
    command("git", ["diff", "--cached", "--binary"], f.project).stdout,
    before,
  );
  assert(!existsSync(join(f.project, "package.json")));
  assert(!existsSync(join(f.project, "AGENTS.md")));
});

test("dry run creates no destination or parent folders; default installation is idempotent", () => {
  const f = fixture();
  assert.equal(f.run("install", "--dry-run").status, 0);
  assert(!existsSync(join(f.project, ".agents")));
  assert.equal(f.run("install").status, 0);
  const original = readFileSync(join(f.target, ".gloaming-skill.json"), "utf8");
  const second = f.run("install");
  assert.equal(second.status, 0, second.stderr);
  assert.match(second.stdout, /Already installed/);
  assert.equal(
    readFileSync(join(f.target, ".gloaming-skill.json"), "utf8"),
    original,
  );
});

test("unmanaged destinations, edited managed files and extra user files are preserved", () => {
  const unmanaged = fixture();
  mkdirSync(unmanaged.target, { recursive: true });
  writeFileSync(join(unmanaged.target, "SKILL.md"), "owner's skill");
  assert.notEqual(unmanaged.run("install", "--update").status, 0);
  assert.equal(
    readFileSync(join(unmanaged.target, "SKILL.md"), "utf8"),
    "owner's skill",
  );
  for (const extra of [false, true]) {
    const f = fixture();
    assert.equal(f.run("install").status, 0);
    const file = join(f.target, extra ? "notes.txt" : "SKILL.md");
    writeFileSync(file, "owner's changes");
    assert.notEqual(f.run("install", "--update").status, 0);
    assert.equal(readFileSync(file, "utf8"), "owner's changes");
  }
});

test("explicit updates replace only unchanged managed content and retain complete references", () => {
  const f = fixture();
  assert.equal(f.run("install").status, 0);
  const bundlePath = join(f.packageRoot, "dist/skill/bundle.json");
  const bundle = JSON.parse(readFileSync(bundlePath, "utf8"));
  bundle.version = `${packageVersion}-test.1`;
  const guide = "Updated application structure.\n";
  writeFileSync(join(f.packageRoot, "dist/skill/structure.md"), guide);
  bundle.files["structure.md"] = hash(guide);
  writeFileSync(bundlePath, JSON.stringify(bundle));
  assert.notEqual(f.run("install").status, 0);
  assert.equal(f.run("install", "--update", "--dry-run").status, 0);
  assert.notEqual(readFileSync(join(f.target, "structure.md"), "utf8"), guide);
  assert.equal(f.run("install", "--update").status, 0);
  assert.equal(readFileSync(join(f.target, "structure.md"), "utf8"), guide);
  assert.equal(
    JSON.parse(readFileSync(join(f.target, ".gloaming-skill.json"), "utf8"))
      .version,
    bundle.version,
  );
  assert.equal(readdirSync(dirname(f.target)).length, 1);
});

test("symbolic-link targets, parents and managed files cannot redirect installation", () => {
  for (const kind of ["target", "parent", "file"]) {
    const f = fixture();
    const outside = join(f.project, "outside");
    mkdirSync(outside);
    if (kind === "target") {
      mkdirSync(dirname(f.target), { recursive: true });
      symlinkSync(outside, f.target, "dir");
    } else if (kind === "parent") {
      symlinkSync(outside, join(f.project, ".agents"), "dir");
    } else {
      assert.equal(f.run("install").status, 0);
      const file = join(f.target, "SKILL.md");
      rmSync(file);
      writeFileSync(join(outside, "SKILL.md"), "preserved");
      symlinkSync(join(outside, "SKILL.md"), file);
    }
    assert.notEqual(f.run("install", "--update").status, 0);
    assert.deepEqual(readdirSync(outside), kind === "file" ? ["SKILL.md"] : []);
  }
});

// Matches the installer's whole error output, so a refusal is attributed to the named path.
const installRefusal = (message: string) =>
  new RegExp(`^${message.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")}\\n$`);

test("parent folders that others can change are refused before anything is created", async (t) => {
  // Reports the chosen paths as another user's or another group's; every other path,
  // and every path that does not exist yet, keeps its real status.
  const reportedAs = (
    f: ReturnType<typeof fixture>,
    paths: Record<string, "user" | "group">,
  ) => {
    const hook = join(f.project, "ownership.mjs");
    writeFileSync(
      hook,
      `import fs from "node:fs";
import { syncBuiltinESMExports } from "node:module";
const paths = ${JSON.stringify(paths)};
const lstatSync = fs.lstatSync;
fs.lstatSync = (path, ...options) => {
  const status = lstatSync(path, ...options);
  if (status && paths[path] === "user") status.uid = process.getuid() + 1;
  if (status && paths[path] === "group") status.gid = process.getgid() + 1;
  return status;
};
syncBuiltinESMExports();
`,
    );
    return ["--import", pathToFileURL(hook).href];
  };
  const parent = (mode: number) => {
    const f = fixture();
    const directory = join(realpathSync(f.project), "parent");
    mkdirSync(directory);
    chmodSync(directory, mode);
    const target = join(directory, ".agents/skills/modular-monolith-patterns");
    return { f, directory, target };
  };
  const refused = (
    f: ReturnType<typeof fixture>,
    node: string[],
    target: string,
    message: string,
  ) => {
    for (const dryRun of [true, false]) {
      const args = ["install", "--target", target];
      if (dryRun) args.push("--dry-run");
      const result = f.runWith(node, ...args);
      assert.notEqual(result.status, 0);
      assert.match(result.stderr, installRefusal(message));
    }
  };

  await t.test("writable by every user", () => {
    const { f, directory, target } = parent(0o777);
    refused(
      f,
      [],
      target,
      `Refuse destination parent writable by other users: ${directory}`,
    );
    assert.deepEqual(readdirSync(directory), []);
  });
  await t.test("writable by another group", () => {
    const { f, directory, target } = parent(0o775);
    refused(
      f,
      reportedAs(f, { [directory]: "group" }),
      target,
      `Refuse destination parent writable by other users: ${directory}`,
    );
    assert.deepEqual(readdirSync(directory), []);
  });
  await t.test("owned by another user", () => {
    const { f, directory, target } = parent(0o755);
    refused(
      f,
      reportedAs(f, { [directory]: "user" }),
      target,
      `Refuse destination parent owned by another user: ${directory}`,
    );
    assert.deepEqual(readdirSync(directory), []);
  });
  await t.test("not a directory", () => {
    const f = fixture();
    const file = join(realpathSync(f.project), ".agents");
    writeFileSync(file, "owner's file");
    refused(
      f,
      [],
      join(file, "skills/modular-monolith-patterns"),
      `Refuse destination parent that is not a directory: ${file}`,
    );
    assert.equal(readFileSync(file, "utf8"), "owner's file");
  });
  await t.test("each created folder is checked before the next", () => {
    const f = fixture();
    const created = join(realpathSync(f.project), ".agents");
    const result = f.runWith(
      reportedAs(f, { [created]: "user" }),
      "install",
      "--target",
      join(created, "skills/modular-monolith-patterns"),
    );
    assert.notEqual(result.status, 0);
    assert.match(
      result.stderr,
      installRefusal(
        `Refuse destination parent owned by another user: ${created}`,
      ),
    );
    assert.deepEqual(readdirSync(created), []);
  });
  await t.test("created folders are writable only by the user", () => {
    // A umask that leaves group write, as with per-user private groups, must not reach the
    // parents the installer creates: a shared primary group could otherwise change them.
    const f = fixture();
    const hook = join(f.project, "umask.mjs");
    writeFileSync(hook, "process.umask(0o002);\n");
    const created = join(realpathSync(f.project), ".agents");
    const result = f.runWith(
      ["--import", pathToFileURL(hook).href],
      "install",
      "--target",
      join(created, "skills/modular-monolith-patterns"),
    );
    assert.equal(result.status, 0, result.stderr);
    for (const directory of [created, join(created, "skills")])
      assert.equal(lstatSync(directory).mode & 0o022, 0, directory);
  });
  // The sticky bit stops other users from replacing entries they do not own, and a
  // per-user private group (Ubuntu's default with umask 002) has no other members.
  for (const [name, mode] of [
    ["shared with the sticky bit", 0o1777],
    ["writable by the user's own group", 0o775],
  ] as const)
    await t.test(`${name} is accepted`, () => {
      const { f, target } = parent(mode);
      const result = f.run("install", "--target", target);
      assert.equal(result.status, 0, result.stderr);
      assert(lstatSync(join(target, "SKILL.md")).isFile());
    });
});

test("corrupt bundles and escaping managed paths fail before destination writes", () => {
  for (const escape of [false, true]) {
    const f = fixture();
    const bundlePath = join(f.packageRoot, "dist/skill/bundle.json");
    if (escape) {
      const bundle = JSON.parse(readFileSync(bundlePath, "utf8"));
      bundle.files["../escape.md"] = "0".repeat(64);
      writeFileSync(bundlePath, JSON.stringify(bundle));
    } else
      writeFileSync(join(f.packageRoot, "dist/skill/SKILL.md"), "tampered");
    assert.notEqual(f.run("install").status, 0);
    assert(!existsSync(join(f.project, ".agents")));
  }
});

// A copy of the package source in its own temporary checkout, built with its own bundle script.
function sourceFixture() {
  const checkout = mkdtempSync(join(scratch, "source-"));
  const packageRoot = join(checkout, "modular-monolith-patterns");
  mkdirSync(packageRoot);
  for (const item of ["eng", "src", "package.json", "tsconfig.json"])
    cpSync(join(root, item), join(packageRoot, item), { recursive: true });
  // The compiler is build tooling, not a bundle input.
  symlinkSync(join(root, "node_modules"), join(packageRoot, "node_modules"));
  writeFileSync(join(packageRoot, "SKILL.md"), "# Skill\n");
  writeFileSync(join(packageRoot, "README.md"), "# Readme\n");
  writeFileSync(join(checkout, "LICENSE"), "fixture license\n");
  const outside = join(checkout, "outside.md");
  writeFileSync(outside, "outside\n");
  for (const args of [
    ["init", "--quiet", "--template="],
    ["config", "core.hooksPath", join(checkout, ".git/no-hooks")],
    [
      "-c",
      "user.name=fixture",
      "-c",
      "user.email=fixture@example.invalid",
      "-c",
      "commit.gpgSign=false",
      "commit",
      "--quiet",
      "--allow-empty",
      "--no-verify",
      "-m",
      "fixture",
    ],
  ])
    assert.equal(command("git", args, checkout).status, 0);
  const build = () =>
    command(
      process.execPath,
      [join(packageRoot, "eng/bundle.ts")],
      packageRoot,
    );
  return { checkout, packageRoot, outside, build };
}

test("the skill build reads only regular inputs and replaces LICENSE without following links", () => {
  for (const kind of ["none", "license"]) {
    const f = sourceFixture();
    const license = join(f.packageRoot, "LICENSE");
    if (kind === "license") symlinkSync(f.outside, license);
    const built = f.build();
    assert.equal(built.status, 0, built.stderr);
    assert.equal(readFileSync(f.outside, "utf8"), "outside\n");
    assert(lstatSync(license).isFile());
    assert.equal(readFileSync(license, "utf8"), "fixture license\n");
    assert.deepEqual(readdirSync(join(f.packageRoot, "dist/skill")).sort(), [
      "README.md",
      "SKILL.md",
      "bundle.json",
    ]);
  }
  for (const kind of ["document", "source license"]) {
    const f = sourceFixture();
    if (kind === "document")
      symlinkSync(f.outside, join(f.packageRoot, "linked.md"));
    else {
      rmSync(join(f.checkout, "LICENSE"));
      symlinkSync(f.outside, join(f.checkout, "LICENSE"));
    }
    const built = f.build();
    assert.notEqual(built.status, 0, kind);
    assert.match(built.stderr, /is not a regular file/, kind);
    assert(!existsSync(join(f.packageRoot, "dist")), kind);
    assert(!existsSync(join(f.packageRoot, "LICENSE")), kind);
  }
});

// Runs pack:check with a stand-in npm and without the hosted-runner checks.
function packCheck(
  base: string,
  npmStub: string,
  destination: string,
  { node = [], env = {} }: { node?: string[]; env?: NodeJS.ProcessEnv } = {},
) {
  const environment: NodeJS.ProcessEnv = {
    ...process.env,
    ...env,
    npm_execpath: npmStub,
  };
  delete environment.GITHUB_ACTIONS;
  const result = spawnSync(
    process.execPath,
    [...node, join(root, "eng/pack-checked.ts"), destination],
    { cwd: base, env: environment, encoding: "utf8", timeout: 60_000 },
  );
  assert(!result.error, result.error?.message);
  return result;
}

// Matches an assertion message exactly, so a refusal is attributed to the named path.
const refusal = (message: string) =>
  new RegExp(`: ${message.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")}\\.\\n`);

test("pack:check refuses linked, foreign or shared destinations before packing", async (t) => {
  const base = realpathSync(mkdtempSync(join(scratch, "pack-")));
  const uid = process.getuid?.();
  // A stand-in npm records the first packing step and stops there.
  const npmLog = join(base, "npm.log");
  const npmStub = join(base, "npm-stub.cjs");
  writeFileSync(
    npmStub,
    `require("node:fs").appendFileSync(${JSON.stringify(npmLog)}, process.argv.slice(2).join(" "));\nprocess.exit(1);\n`,
  );
  const refused = (destination: string, node: string[] = []) => {
    rmSync(npmLog, { force: true });
    const result = packCheck(base, npmStub, destination, { node });
    assert.notEqual(result.status, 0);
    return {
      stderr: result.stderr,
      npm: existsSync(npmLog) ? readFileSync(npmLog, "utf8") : "",
    };
  };
  const hook = (name: string, source: string) => {
    writeFileSync(join(base, name), source);
    return ["--import", pathToFileURL(join(base, name)).href];
  };

  const accepted = join(base, "owned/packages");
  assert.equal(refused(accepted).npm, "run check:source");
  assert.deepEqual(readdirSync(accepted), []);

  const real = join(base, "real");
  mkdirSync(real);
  symlinkSync(real, join(base, "linked"));
  const shared = join(base, "shared");
  mkdirSync(shared);
  chmodSync(shared, 0o777);
  // Reports another account as the current user, so the fixture's own ancestors are foreign.
  const otherUser = hook(
    "other-user.mjs",
    `process.getuid = () => ${(uid ?? 0) + 1};\n`,
  );
  // Reports only the existing destination as another user's; every ancestor stays trusted.
  const theirs = join(base, "theirs");
  mkdirSync(theirs);
  const theirOwner = hook(
    "their-destination.mjs",
    `import fs from "node:fs";
import { syncBuiltinESMExports } from "node:module";
const lstatSync = fs.lstatSync;
fs.lstatSync = (path, ...options) => {
  const status = lstatSync(path, ...options);
  if (path === ${JSON.stringify(theirs)}) status.uid = ${(uid ?? 0) + 1};
  return status;
};
syncBuiltinESMExports();
`,
  );
  const cases: [string, string, string[], RegExp][] = [
    [
      "linked destination",
      join(base, "linked"),
      [],
      refusal(`${join(base, "linked")} is a symbolic link`),
    ],
    [
      "linked ancestor",
      join(base, "linked/packages"),
      [],
      refusal(`${join(base, "linked")} is a symbolic link`),
    ],
    [
      "shared ancestor",
      join(shared, "packages"),
      [],
      refusal(`${shared} is writable by other users`),
    ],
    [
      "foreign ancestors",
      join(base, "foreign/packages"),
      otherUser,
      /is owned by another user\.\n/,
    ],
    [
      "foreign destination",
      theirs,
      theirOwner,
      refusal(`${theirs} is owned by another user`),
    ],
  ];
  // Root may own ancestors, but not the destination itself.
  if (uid !== undefined && uid !== 0)
    cases.push([
      "root-owned destination",
      "/",
      [],
      refusal("/ is owned by another user"),
    ]);
  for (const [name, destination, node, reason] of cases)
    await t.test(name, () => {
      const result = refused(destination, node);
      assert.match(result.stderr, reason);
      assert.equal(result.npm, "");
    });
  assert.deepEqual(readdirSync(real), []);
  assert.deepEqual(readdirSync(shared), []);
  assert.deepEqual(readdirSync(theirs), []);
  assert(!existsSync(join(base, "foreign")));
});

test("pack:check refuses a destination replaced while packing", async (t) => {
  const base = realpathSync(mkdtempSync(join(scratch, "swap-")));
  // A stand-in npm passes every step. During the packed tests it moves the destination aside,
  // with the staging directory inside it, and puts a link or a new directory in its place.
  // Without the final check, the tested tarball would be copied into whatever is there now.
  const npmStub = join(base, "npm-stub.cjs");
  writeFileSync(
    npmStub,
    `const fs = require("node:fs");
const path = require("node:path");
const args = process.argv.slice(2);
if (args[0] === "pack") {
  const staging = args[args.indexOf("--pack-destination") + 1];
  fs.writeFileSync(path.join(staging, "fixture-1.0.0.tgz"), "tarball\\n");
  console.log(JSON.stringify([{ filename: "fixture-1.0.0.tgz" }]));
} else if (args[1] === "test:packed" && process.env.SWAP !== "none") {
  const { SWAP, SWAP_DESTINATION: destination, SWAP_MOVED: moved } = process.env;
  fs.renameSync(destination, moved);
  if (SWAP === "link") fs.symlinkSync(moved, destination);
  else {
    fs.mkdirSync(destination);
    const staging = path.dirname(process.env.GLOAMING_SKILL_PACK_MANIFEST);
    fs.renameSync(path.join(moved, path.basename(staging)), staging);
  }
}
`,
  );
  const swapped = (swap: string) => {
    const destination = join(base, swap, "packages");
    const moved = join(base, swap, "moved");
    const result = packCheck(base, npmStub, destination, {
      env: { SWAP: swap, SWAP_DESTINATION: destination, SWAP_MOVED: moved },
    });
    return { result, destination, moved };
  };

  await t.test("unchanged destination receives the tarball", () => {
    const { result, destination } = swapped("none");
    assert.equal(result.status, 0, result.stderr);
    assert.deepEqual(readdirSync(destination), ["fixture-1.0.0.tgz"]);
  });
  await t.test("destination replaced by a link", () => {
    const { result, destination, moved } = swapped("link");
    assert.notEqual(result.status, 0);
    assert.match(result.stderr, refusal(`${destination} is a symbolic link`));
    assert(lstatSync(destination).isSymbolicLink());
    assert.deepEqual(readdirSync(moved), []);
  });
  await t.test("destination replaced by another directory", () => {
    const { result, destination, moved } = swapped("directory");
    assert.notEqual(result.status, 0);
    assert.match(
      result.stderr,
      refusal("The output directory changed while packing"),
    );
    assert.deepEqual(readdirSync(destination), []);
    assert.deepEqual(readdirSync(moved), []);
  });
});
