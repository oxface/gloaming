import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { load } from "js-yaml";

const workflow = (name: string) =>
  String(
    readFileSync(
      new URL(`../../.github/workflows/${name}.yml`, import.meta.url),
    ),
  );
const release = load(workflow("qualify-release")) as {
  jobs: Record<
    string,
    { needs?: string[]; with?: unknown; if?: string; steps: { run?: string }[] }
  >;
};

test("a rolling release PR cannot create tags or dispatch a publisher", () => {
  const proposal = workflow("release-please");
  assert.match(proposal, /skip-github-release: true/);
  assert.doesNotMatch(proposal, /gh workflow run|actions: write/);
});

test("only successful full validation and all selected package proofs can qualify a release", () => {
  assert.deepEqual(release.jobs.qualified?.needs, [
    "candidate",
    "checks",
    "runtime",
    "nuget",
    "npm",
  ]);
  assert.deepEqual(release.jobs.release?.needs, ["candidate", "qualified"]);
  assert.match(
    String(release.jobs.release?.if),
    /needs\.qualified\.result == 'success'/,
  );
  assert.deepEqual(release.jobs.checks?.with, {
    native_mode: "full",
    release_tools: true,
  });
  assert.deepEqual(release.jobs.runtime?.with, { mode: "full" });
  assert.deepEqual(release.jobs.publish_nuget?.needs, [
    "candidate",
    "release",
    "nuget",
  ]);
  assert.deepEqual(release.jobs.publish_npm?.needs, [
    "candidate",
    "release",
    "npm",
  ]);
  assert.match(
    String(release.jobs.publish_nuget?.if),
    /needs\.release\.result == 'success'.*needs\.nuget\.result == 'success'/,
  );
  assert.match(
    String(release.jobs.publish_npm?.if),
    /needs\.release\.result == 'success'.*needs\.npm\.result == 'success'/,
  );
  assert.deepEqual(release.jobs.announce?.needs, [
    "candidate",
    "release",
    "publish_nuget",
    "publish_npm",
  ]);
});

test("the qualification shell rejects red or absent proofs even if another component passed", (context) => {
  const gate = release.jobs.qualified?.steps[0]?.run;
  assert(gate);
  const scratch = mkdtempSync(join(tmpdir(), "release-qualification-"));
  context.after(() => rmSync(scratch, { recursive: true, force: true }));
  const run = (overrides: Record<string, string>) =>
    spawnSync("bash", ["-euo", "pipefail", "-c", gate], {
      env: {
        ...process.env,
        CHECKS_RESULT: "success",
        RUNTIME_RESULT: "success",
        NUGET_RESULT: "success",
        NUGET_VERSION: "0.1.3",
        NUGET_ARTIFACT: "123",
        NPM_RESULT: "skipped",
        NPM_VERSION: "",
        NPM_ARTIFACT: "",
        RELEASE_PR: "126",
        GITHUB_SHA: "a".repeat(40),
        GITHUB_STEP_SUMMARY: "/dev/null",
        RUNNER_TEMP: scratch,
        ...overrides,
      },
      encoding: "utf8",
    });
  assert.equal(run({}).status, 0);
  for (const changed of [
    { RUNTIME_RESULT: "failure" },
    { CHECKS_RESULT: "cancelled" },
    { NUGET_RESULT: "skipped" },
    { NUGET_ARTIFACT: "" },
    { NPM_RESULT: "success" },
    { NPM_VERSION: "0.1.4", NPM_RESULT: "failure" },
  ]) {
    const result = run(changed);
    assert.equal(result.status, 1, result.stderr);
  }
});

test("an unsuccessful selected upload prevents tag and release creation", () => {
  const gate = release.jobs.announce?.steps[0]?.run;
  assert(gate);
  const run = (npm: string) =>
    spawnSync("bash", ["-euo", "pipefail", "-c", gate], {
      env: {
        ...process.env,
        NUGET_VERSION: "0.1.3",
        NUGET_RESULT: "success",
        NPM_VERSION: "0.1.3",
        NPM_RESULT: npm,
      },
    });
  assert.equal(run("success").status, 0);
  assert.equal(run("skipped").status, 1);
  assert.equal(run("failure").status, 1);
});
