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
    {
      needs?: string[];
      with?: unknown;
      if?: string;
      environment?: string;
      permissions?: Record<string, string>;
      steps: { run?: string }[];
    }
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
    verify_skill: "${{ needs.candidate.outputs.npm == '' }}",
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
        NUGET_NOTES: "bm90ZXM=",
        NPM_RESULT: "skipped",
        NPM_VERSION: "",
        NPM_ARTIFACT: "",
        NPM_NOTES: "",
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
    { NUGET_ARTIFACT: "not-an-artifact-id" },
    { NUGET_NOTES: "" },
    { NPM_RESULT: "success" },
    { NPM_VERSION: "0.1.4", NPM_RESULT: "failure" },
  ]) {
    const result = run(changed);
    assert.equal(result.status, 1, result.stderr);
  }
});

test("the protected publication preflight needs no switch and blocks existing tags or lookup failures", () => {
  const preflight = release.jobs.release;
  assert(preflight);
  assert.equal(preflight.environment, "release");
  assert.equal(preflight.permissions?.["id-token"], undefined);
  assert.equal(preflight.steps.length, 1);
  const guard = preflight.steps[0]?.run;
  assert(guard);
  const mock = `git() {
    [[ "$1" == ls-remote && "$2" == 'https://github.com/oxface/gloaming.git' ]] || return 99
    printf '%s\\n' "$3" >&2
    [[ "$3" != "$UNAVAILABLE_REF" ]] || return 2
    if [[ "$3" == "$EXISTING_REF" ]]; then printf 'existing\\n'; fi
  }
`;
  const run = (overrides: Record<string, string> = {}) =>
    spawnSync("bash", ["-eo", "pipefail", "-c", mock + guard], {
      env: {
        PATH: process.env.PATH,
        GITHUB_REPOSITORY: "oxface/gloaming",
        NUGET_VERSION: "0.1.3",
        NPM_VERSION: "0.1.4",
        EXISTING_REF: "",
        UNAVAILABLE_REF: "",
        ...overrides,
      },
      encoding: "utf8",
    });
  const clear = run();
  const nuget = "refs/tags/gloaming-v0.1.3";
  const npm = "refs/tags/modular-monolith-patterns-v0.1.4";
  assert.equal(clear.status, 0, clear.stderr);
  assert.equal(clear.stderr, `${nuget}\n${npm}\n`);
  for (const ref of [nuget, npm]) {
    const existing = run({ EXISTING_REF: ref });
    assert.equal(existing.status, 1, existing.stderr);
    assert.match(existing.stdout, /already exists/);
    assert.equal(run({ UNAVAILABLE_REF: ref }).status, 2);
  }
  const onlyNuget = run({ NPM_VERSION: "" });
  assert.equal(onlyNuget.status, 0, onlyNuget.stderr);
  assert.equal(onlyNuget.stderr, `${nuget}\n`);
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

test("announcement uses the selected notes and refuses a conflicting tag", (context) => {
  const announce = release.jobs.announce?.steps.at(-1)?.run;
  assert(announce);
  const scratch = mkdtempSync(join(tmpdir(), "release-announcement-"));
  context.after(() => rmSync(scratch, { recursive: true, force: true }));
  const mock = `git() { printf '%s' "$EXISTING_REF"; }
gh() {
  case "$1 $2" in
    'api --method') printf '%s\n' "$*" ;;
    'api repos/oxface/gloaming/git/ref/tags/gloaming-v0.1.3') printf '%s\n' "$TAG_SHA" ;;
    'release view') return 1 ;;
    'release create') printf 'release create\n'; for last in "$@"; do :; done; cat "$last" ;;
    'pr edit') printf '%s\n' "$*" ;;
    *) return 99 ;;
  esac
}
`;
  const sha = "a".repeat(40);
  const run = (env: Record<string, string> = {}) =>
    spawnSync("bash", ["-euo", "pipefail", "-c", mock + announce], {
      env: {
        ...process.env,
        TMPDIR: scratch,
        GITHUB_REPOSITORY: "oxface/gloaming",
        GITHUB_SHA: sha,
        RELEASE_PR: "126",
        NUGET_VERSION: "0.1.3",
        NUGET_NOTES: Buffer.from("Exact version notes").toString("base64"),
        NPM_VERSION: "",
        NPM_NOTES: "",
        EXISTING_REF: "",
        TAG_SHA: sha,
        ...env,
      },
      encoding: "utf8",
    });
  const accepted = run();
  assert.equal(accepted.status, 0, accepted.stderr);
  assert(
    accepted.stdout.includes(`ref=refs/tags/gloaming-v0.1.3 -f sha=${sha}`),
  );
  assert(accepted.stdout.includes("release create\nExact version notes"));

  for (const blocked of [
    run({ EXISTING_REF: "existing", TAG_SHA: "b".repeat(40) }),
    run({ NUGET_NOTES: "" }),
  ]) {
    assert.equal(blocked.status, 1, blocked.stderr);
    assert.equal(blocked.stdout, "");
  }
});
