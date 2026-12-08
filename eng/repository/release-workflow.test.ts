import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import {
  mkdirSync,
  mkdtempSync,
  readFileSync,
  rmSync,
  writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { load } from "js-yaml";

const read = (path: string) =>
  readFileSync(new URL(`../../${path}`, import.meta.url), "utf8");

type Step = {
  id?: string;
  name?: string;
  if?: string;
  uses?: string;
  run?: string;
  env?: Record<string, string>;
  with?: Record<string, unknown>;
};
type Job = {
  name?: string;
  needs?: string | string[];
  if?: string;
  uses?: string;
  with?: Record<string, unknown>;
  environment?: string;
  permissions?: Record<string, string>;
  outputs?: Record<string, string>;
  steps?: Step[];
};
type Workflow = {
  on: Record<string, unknown>;
  permissions: Record<string, string>;
  concurrency?: { group: string; "cancel-in-progress": boolean };
  jobs: Record<string, Job>;
};

const release = load(read(".github/workflows/release.yml")) as Workflow;
const nuget = load(read(".github/workflows/nuget-packages.yml")) as Workflow;
const config = JSON.parse(read("release-please-config.json")) as Record<
  string,
  unknown
>;
const step = (job: string, id: string) =>
  release.jobs[job]?.steps?.find((candidate) => candidate.id === id);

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

test("merging the release PR tags drafts and publishes from main without another qualification run", () => {
  assert.deepEqual(Object.keys(release.on).sort(), [
    "push",
    "workflow_dispatch",
  ]);
  assert.deepEqual(release.on.push, { branches: ["main"] });
  assert.deepEqual(release.permissions, { contents: "read" });
  assert.deepEqual(release.concurrency, {
    group: "release",
    "cancel-in-progress": false,
  });
  assert.deepEqual(Object.keys(release.jobs), [
    "release-please",
    "select",
    "nuget",
    "npm",
    "publish-nuget",
    "publish-npm",
    "announce",
  ]);
  assert.deepEqual(
    ["nuget", "npm", "publish-nuget", "publish-npm"].map(
      (id) => release.jobs[id]?.name,
    ),
    [
      "NuGet packages",
      "npm skill package",
      "Publish to NuGet",
      "Publish to npm",
    ],
  );
  for (const job of Object.values(release.jobs)) {
    assert.doesNotMatch(
      JSON.stringify(job),
      /repository-checks|wholesale-runtime|verify:packages|verify:kafka/,
    );
  }
  assert.match(
    release.jobs["release-please"]?.if ?? "",
    /^github\.event_name == 'push' && /,
  );
  const proposal = step("release-please", "release");
  assert.match(
    proposal?.uses ?? "",
    /^googleapis\/release-please-action@[0-9a-f]{40}$/,
  );
  assert.equal(proposal?.with?.["skip-github-release"], undefined);
  assert.equal(config.draft, true);
  assert.equal(config["force-tag-creation"], true);
  assert.deepEqual(release.jobs.nuget?.with, {
    ref: "${{ needs.select.outputs.nuget_sha }}",
    version: "${{ needs.select.outputs.nuget_version }}",
  });
});

test("release proposals refresh their source even when the changelog is unchanged", () => {
  assert.equal(config["always-update"], true);
});

test("NuGet proof output requires both successful verifiers and both reports", (context) => {
  const call = nuget.on.workflow_call as {
    outputs: Record<string, { value: string }>;
  };
  assert.equal(
    call.outputs.package_proofs?.value,
    "${{ jobs.verify.outputs.package_proofs }}",
  );
  const verify = nuget.jobs.verify!;
  assert.equal(
    verify.outputs?.package_proofs,
    "${{ steps.proof.outputs.package_proofs }}",
  );
  const step = verify.steps?.find((step) => step.id === "proof");
  assert(step?.run);
  assert.equal(step.env?.CONSUMER_OUTCOME, "${{ steps.consumers.outcome }}");
  assert.equal(step.env?.KAFKA_OUTCOME, "${{ steps.kafka.outcome }}");
  const scratch = mkdtempSync(join(tmpdir(), "nuget-proof-"));
  context.after(() => rmSync(scratch, { recursive: true, force: true }));
  for (const directory of ["package-proof", "kafka-proof"])
    mkdirSync(join(scratch, directory));
  const run = (env: Record<string, string> = {}) =>
    bash(
      step.run!,
      {
        RUNNER_TEMP: scratch,
        CONSUMER_OUTCOME: "success",
        KAFKA_OUTCOME: "success",
        ...env,
      },
      scratch,
    );
  assert.equal(run().status, 1, "Both summaries missing");
  writeFileSync(
    join(scratch, "package-proof", "summary.json"),
    '{"profiles":["example"]}',
  );
  assert.equal(run().status, 1, "Kafka summary missing");
  writeFileSync(join(scratch, "kafka-proof", "summary.json"), "");
  assert.equal(run().status, 1, "Kafka summary empty");
  writeFileSync(
    join(scratch, "kafka-proof", "summary.json"),
    '{"cases":[{"result":"pass"}]}',
  );
  for (const key of ["CONSUMER_OUTCOME", "KAFKA_OUTCOME"])
    for (const outcome of ["", "skipped", "failure", "cancelled"]) {
      const rejected = run({ [key]: outcome });
      assert.equal(rejected.status, 1);
      assert.equal(rejected.output, "");
    }
  const passed = run();
  assert.equal(passed.status, 0, passed.stderr);
  assert.equal(passed.output, "package_proofs=verified\n");
});

test("package preparation and registry publication use separate jobs and the same-run artifact", () => {
  assert.deepEqual(Object.keys(nuget.on), ["workflow_call"]);
  assert.deepEqual(nuget.permissions, { contents: "read" });
  const prepared = [
    ...Object.values(nuget.jobs),
    release.jobs.npm!,
  ] satisfies Job[];
  for (const job of prepared) {
    assert.deepEqual(job.permissions, { contents: "read" });
    assert.equal(job.environment, undefined);
  }
  assert.equal(nuget.jobs.verify?.if, "inputs.verify");
  const packed = nuget.jobs.pack!.steps!.map((s) => s.run ?? "").join("\n");
  assert(
    packed.includes(
      'dotnet pack @eng/release/pack.rsp --output "$RUNNER_TEMP/packages"\n',
    ),
  );
  assert.doesNotMatch(packed, /GloamingReadmeRef/);

  for (const [publisher, preparation, environment] of [
    ["publish-nuget", "nuget", "nuget"],
    ["publish-npm", "npm", "npm"],
  ] as const) {
    const job = release.jobs[publisher]!;
    assert.deepEqual(job.needs, ["select", preparation]);
    assert.equal(job.if, `needs.${preparation}.result == 'success'`);
    assert.equal(job.environment, environment);
    assert.deepEqual(job.permissions, {
      contents: "read",
      "id-token": "write",
    });
    assert(
      !job.steps!.some((s) =>
        /npm (?:ci|install)|dotnet (?:run|build|pack)|run check/.test(
          s.run ?? "",
        ),
      ),
    );
    const download = job.steps!.find((s) =>
      s.uses?.startsWith("actions/download-artifact@"),
    );
    assert.equal(
      download?.with?.["artifact-ids"],
      `\${{ needs.${preparation}.outputs.artifact_id }}`,
    );
    assert.equal(download?.with?.["digest-mismatch"], "error");
    assert.doesNotMatch(JSON.stringify(job), /secrets\.|NODE_AUTH_TOKEN/);
  }
  const push = release.jobs["publish-nuget"]!.steps!.at(-1)?.run ?? "";
  assert.match(push, /dotnet nuget push .* --skip-duplicate$/);
  const publish = release.jobs["publish-npm"]!.steps!.at(-1)?.run ?? "";
  assert.match(publish, /--ignore-scripts/);

  for (const workflow of [release, nuget])
    for (const job of Object.values(workflow.jobs))
      for (const s of job.steps ?? [])
        if (s.uses) assert.match(s.uses, /@[0-9a-f]{40}$/);
});

test("release selection accepts only created or requested tags on main", (context) => {
  const select = release.jobs.select!;
  assert.equal(select.needs, "release-please");
  assert.deepEqual(select.permissions, { contents: "read" });
  assert.match(select.if ?? "", /!cancelled\(\)/);
  assert.match(select.if ?? "", /needs\.release-please\.result == 'skipped'/);
  const script = step("select", "select")?.run;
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

test("only drafts whose registry upload succeeded become public releases", (context) => {
  const announce = release.jobs.announce!;
  assert.deepEqual(announce.needs, ["select", "publish-nuget", "publish-npm"]);
  assert.match(announce.if ?? "", /!cancelled\(\)/);
  assert.deepEqual(announce.permissions, { contents: "write" });
  const script = announce.steps?.[0]?.run;
  assert(script);
  const scratch = mkdtempSync(join(tmpdir(), "release-announcement-"));
  context.after(() => rmSync(scratch, { recursive: true, force: true }));
  const gh = `gh() { printf '%s\\n' "$*"; }\n`;
  const run = (env: Record<string, string>) =>
    bash(
      gh + script,
      {
        NUGET_TAG: "gloaming-v0.1.3",
        NUGET_RESULT: "success",
        NPM_TAG: "",
        NPM_RESULT: "skipped",
        ...env,
      },
      scratch,
    );

  const nugetOnly = run({});
  assert.equal(nugetOnly.status, 0, nugetOnly.stderr);
  assert.equal(
    nugetOnly.stdout,
    "release edit gloaming-v0.1.3 --repo oxface/gloaming --draft=false --latest=true\n",
  );

  const both = run({
    NPM_TAG: "modular-monolith-patterns-v0.2.0",
    NPM_RESULT: "success",
  });
  assert.equal(both.status, 0, both.stderr);
  assert.equal(
    both.stdout,
    "release edit modular-monolith-patterns-v0.2.0 --repo oxface/gloaming --draft=false --latest=false\n" +
      "release edit gloaming-v0.1.3 --repo oxface/gloaming --draft=false --latest=true\n",
  );

  const partial = run({
    NPM_TAG: "modular-monolith-patterns-v0.2.0",
    NPM_RESULT: "failure",
  });
  assert.equal(partial.status, 1);
  assert.match(
    partial.stdout,
    /modular-monolith-patterns-v0\.2\.0 stays a draft/,
  );
  assert.match(partial.stdout, /release edit gloaming-v0\.1\.3 /);

  const skipped = run({ NUGET_RESULT: "skipped" });
  assert.equal(skipped.status, 1);
  assert.doesNotMatch(skipped.stdout, /release edit/);
});
