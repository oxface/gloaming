import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import {
  mkdtempSync,
  readdirSync,
  readFileSync,
  rmSync,
  writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { load } from "js-yaml";

const workflows = new URL("../../.github/workflows/", import.meta.url);

type Step = { id?: string; uses?: string; run?: string };
type Container = string | { image?: string };
type Job = {
  needs?: string | string[];
  if?: string;
  uses?: string;
  permissions?: Record<string, string>;
  container?: Container;
  services?: Record<string, Container>;
  steps?: Step[];
};
type Workflow = { jobs: Record<string, Job> };

const read = (file: string) =>
  load(readFileSync(new URL(file, workflows), "utf8")) as Workflow;
const release = read("release.yml");

function bash(
  script: string,
  env: Record<string, string>,
  scratch: string,
): { status: number | null; stdout: string; stderr: string; output: string } {
  const output = join(scratch, "output");
  const summary = join(scratch, "summary");
  writeFileSync(output, "");
  writeFileSync(summary, "");
  const result = spawnSync("bash", ["-e", "-c", script], {
    env: {
      PATH: process.env.PATH,
      GITHUB_REPOSITORY: "oxface/gloaming",
      GITHUB_OUTPUT: output,
      GITHUB_STEP_SUMMARY: summary,
      ...env,
    },
    encoding: "utf8",
  });
  return {
    status: result.status,
    stdout: result.stdout,
    stderr: result.stderr,
    output: readFileSync(output, "utf8"),
  };
}

test("every workflow pins third-party actions to a full commit SHA", () => {
  const files = readdirSync(workflows).filter((file) => file.endsWith(".yml"));
  assert(files.includes("release.yml"));
  for (const file of files)
    for (const [id, job] of Object.entries(read(file).jobs)) {
      const uses = [job.uses, ...(job.steps ?? []).map((s) => s.uses)];
      for (const action of uses)
        if (action && !action.startsWith("./"))
          assert.match(action, /@[0-9a-f]{40}$/, `${file} ${id}: ${action}`);
    }
});

test("every workflow pins job and service container images to a digest", () => {
  const image = (container: Container) =>
    typeof container === "string" ? container : container.image;
  const files = readdirSync(workflows).filter((file) => file.endsWith(".yml"));
  for (const file of files)
    for (const [id, job] of Object.entries(read(file).jobs)) {
      const containers = [job.container, ...Object.values(job.services ?? {})];
      for (const container of containers) {
        const reference = container && image(container);
        if (reference)
          assert.match(
            reference,
            /^[^\s@]+:[^\s@]+@sha256:[0-9a-f]{64}$/,
            `${file} ${id}: ${reference}`,
          );
      }
    }
});

test("release selection accepts only created or requested tags on main", (context) => {
  const select = release.jobs.select!;
  assert.equal(select.needs, "release-please");
  assert.deepEqual(select.permissions, { contents: "read" });
  assert.match(select.if ?? "", /!cancelled\(\)/);
  assert.match(select.if ?? "", /needs\.release-please\.result == 'skipped'/);
  const script = select.steps?.find((s) => s.id === "select")?.run;
  assert(script);
  const scratch = mkdtempSync(join(tmpdir(), "release-selection-"));
  context.after(() => rmSync(scratch, { recursive: true, force: true }));
  const sha = "a".repeat(40);
  const gh = `gh() {
  [[ "$1" == api ]] || return 99
  case "$2" in
    repos/oxface/gloaming/git/ref/tags/*) printf '%s\\n' "$TAG_SHA" ;;
    "repos/oxface/gloaming/compare/main...$TAG_SHA") printf '%s\\n' "$COMPARE" ;;
    *) return 98 ;;
  esac
}
`;
  const run = (env: Record<string, string>) =>
    bash(
      gh + script,
      {
        GITHUB_EVENT_NAME: "push",
        REQUESTED_TAG: "",
        NUGET_CREATED_TAG: "",
        NPM_CREATED_TAG: "",
        TAG_SHA: sha,
        COMPARE: "identical",
        ...env,
      },
      scratch,
    );

  const quiet = run({});
  assert.equal(quiet.status, 0, quiet.stderr);
  assert.equal(quiet.output, "");

  const grouped = run({
    NUGET_CREATED_TAG: "gloaming-v0.1.3",
    NPM_CREATED_TAG: "modular-monolith-patterns-v0.2.0",
  });
  assert.equal(grouped.status, 0, grouped.stderr);
  assert.equal(
    grouped.output,
    `nuget_tag=gloaming-v0.1.3\nnuget_version=0.1.3\nnuget_sha=${sha}\n` +
      `npm_tag=modular-monolith-patterns-v0.2.0\nnpm_version=0.2.0\nnpm_sha=${sha}\n`,
  );

  const recovery = run({
    GITHUB_EVENT_NAME: "workflow_dispatch",
    REQUESTED_TAG: "modular-monolith-patterns-v0.2.0",
    NUGET_CREATED_TAG: "gloaming-v9.9.9",
    COMPARE: "behind",
  });
  assert.equal(recovery.status, 0, recovery.stderr);
  assert.equal(
    recovery.output,
    `npm_tag=modular-monolith-patterns-v0.2.0\nnpm_version=0.2.0\nnpm_sha=${sha}\n`,
  );

  for (const [env, message] of [
    [
      { GITHUB_EVENT_NAME: "workflow_dispatch", REQUESTED_TAG: "v0.1.3" },
      "is not a Gloaming release tag",
    ],
    [
      {
        GITHUB_EVENT_NAME: "workflow_dispatch",
        REQUESTED_TAG: "gloaming-v0.1.3-rc.1",
      },
      "does not name a stable version",
    ],
    [
      {
        NUGET_CREATED_TAG: "gloaming-v0.1.3",
        TAG_SHA: "",
      },
      "is not a lightweight tag of a commit",
    ],
    [
      {
        NUGET_CREATED_TAG: "gloaming-v0.1.3",
        COMPARE: "diverged",
      },
      "does not point to a commit on main",
    ],
  ] as const) {
    const rejected = run(env);
    assert.equal(rejected.status, 1, rejected.stderr);
    assert.match(rejected.stdout, new RegExp(message));
    assert.equal(rejected.output, "");
  }
});
