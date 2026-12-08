import "./git-fixture.ts";
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import {
  cpSync,
  existsSync,
  mkdirSync,
  mkdtempSync,
  readFileSync,
  readdirSync,
  rmSync,
  symlinkSync,
  writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import test, { after, before } from "node:test";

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
  const run = (...args: string[]) =>
    command(
      process.execPath,
      [join(packageRoot, "dist/cli.js"), ...args],
      project,
    );
  return { project, packageRoot, target, run };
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
