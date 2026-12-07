import "./git-fixture.ts";
import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import {
  mkdirSync,
  mkdtempSync,
  readFileSync,
  rmSync,
  writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { dirname, resolve } from "node:path";
import test from "node:test";
import { load } from "js-yaml";

const script = resolve(import.meta.dirname, "release-version-only.ts");
const props = "src/Directory.Build.props";
const manifest = ".release-please-manifest.json";
const skill = "modular-monolith-patterns/package.json";
const lock = "modular-monolith-patterns/package-lock.json";
const propsAt = (version: string) =>
  `<Project>\n  <!-- x-release-please-start-version -->\n  <VersionPrefix>${version}</VersionPrefix>\n  <!-- x-release-please-end -->\n  <AssemblyVersion>1.0.0.0</AssemblyVersion>\n</Project>\n`;

test("only a release-only Git range narrows native selection", () => {
  const cwd = mkdtempSync(resolve(tmpdir(), "gloaming-release-scope-"));
  const git = (...args: string[]) =>
    execFileSync("git", args, { cwd, encoding: "utf8" }).trim();
  const put = (path: string, contents: string) => {
    const target = resolve(cwd, path);
    mkdirSync(dirname(target), { recursive: true });
    writeFileSync(target, contents);
  };
  const commit = () => {
    git("add", ".");
    git("commit", "-qm", "fixture");
    return git("rev-parse", "HEAD");
  };
  try {
    git("init", "-q", "-b", "main");
    git("config", "user.name", "Fixture");
    git("config", "user.email", "fixture@example.test");
    git("config", "core.hooksPath", "/dev/null");
    put(props, propsAt("1.2.3"));
    put(manifest, '{".":"1.2.3","modular-monolith-patterns":"1.2.3"}');
    put(skill, '{"version":"1.2.3","scripts":{"test":"test"}}');
    put(
      lock,
      '{"version":"1.2.3","packages":{"":{"version":"1.2.3"},"node_modules/example":{"version":"1.2.3"}}}',
    );
    put("CHANGELOG.md", "old\n");
    put("modular-monolith-patterns/CHANGELOG.md", "old\n");
    const beforeVerifier = commit();
    const verifier = "eng/repository/release-version-only.ts";
    put(verifier, readFileSync(script, "utf8"));
    const base = commit();
    put(props, propsAt("1.2.4"));
    put(manifest, '{".":"1.2.4","modular-monolith-patterns":"1.2.4"}');
    put(skill, '{"version":"1.2.4","scripts":{"test":"test"}}');
    put(
      lock,
      '{"version":"1.2.4","packages":{"":{"version":"1.2.4"},"node_modules/example":{"version":"1.2.3"}}}',
    );
    put("CHANGELOG.md", "release\nold\n");
    put("modular-monolith-patterns/CHANGELOG.md", "release\nold\n");
    const release = commit();
    const classify = (from: string, to: string) =>
      execFileSync(process.execPath, [script, from, to], {
        cwd,
        encoding: "utf8",
      }).trim();
    assert.equal(classify(base, release), "true");
    assert.equal(classify(base, base), "false");
    assert.equal(classify("f".repeat(40), release), "false");

    const workflow = load(
      readFileSync(
        resolve(import.meta.dirname, "../../.github/workflows/ci.yml"),
        "utf8",
      ),
    ) as { jobs: { changes: { steps: { id?: string; run?: string }[] } } };
    const step = workflow.jobs.changes.steps.find(
      ({ id }) => id === "release_version",
    )?.run;
    assert(step);
    const runStep = (from: string, to: string) => {
      const output = resolve(cwd, ".step-output");
      rmSync(output, { force: true });
      execFileSync("bash", ["-eo", "pipefail", "-c", step], {
        cwd,
        env: {
          ...process.env,
          CI_BASE: from,
          GITHUB_SHA: to,
          GITHUB_OUTPUT: output,
        },
      });
      const result = readFileSync(output, "utf8");
      rmSync(output);
      return result;
    };
    assert.equal(runStep(base, release), "version_only=true\n");
    assert.equal(runStep(beforeVerifier, release), "version_only=false\n");
    put(verifier, 'throw new Error("Proposed verifier must not execute");\n');
    assert.equal(runStep(base, commit()), "version_only=false\n");

    const extras: [string, string][] = [
      [props, propsAt("1.2.4").replace("1.0.0.0", "2.0.0.0")],
      [
        props,
        propsAt("1.2.4").replace(
          "x-release-please-start-version",
          "other-marker",
        ),
      ],
      [skill, '{"version":"1.2.4","scripts":{"test":"new"}}'],
      [
        lock,
        '{"version":"1.2.4","packages":{"":{"version":"1.2.4"},"node_modules/example":{"version":"1.2.4"}}}',
      ],
      [
        manifest,
        '{".":"1.2.4","modular-monolith-patterns":"1.2.4","other":"1.2.4"}',
      ],
      ["src/Library.cs", "// other input\n"],
      [".github/workflows/ci.yml", "# other input\n"],
    ];
    for (const [path, content] of extras) {
      git("reset", "--hard", release);
      put(path, content);
      assert.equal(classify(base, commit()), "false", path);
    }
    git("reset", "--hard", release);
    git("update-index", "--chmod=+x", props);
    git("commit", "-qm", "mode change");
    assert.equal(classify(base, git("rev-parse", "HEAD")), "false");
  } finally {
    rmSync(cwd, { recursive: true, force: true });
  }
});
