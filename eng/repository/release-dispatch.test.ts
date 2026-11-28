import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { readFileSync } from "node:fs";
import test from "node:test";
import { load } from "js-yaml";

type Step = {
  id: string;
  if?: string;
  env?: Record<string, string>;
  run: string;
};
type Workflow = {
  on: Record<string, { inputs?: Record<string, unknown> }>;
  jobs: Record<
    string,
    {
      if: string;
      permissions: Record<string, string>;
      environment?: string;
      steps: Step[];
    }
  >;
};
const readWorkflow = (file: string) =>
  load(
    readFileSync(
      new URL(`../../.github/workflows/${file}`, import.meta.url),
      "utf8",
    ),
  ) as Workflow;
const automatic = readWorkflow("release-please.yml");
const manual = readWorkflow("publish-packages.yml");
const automaticJob = automatic.jobs.propose!;
const manualJob = manual.jobs.dispatch!;

// Record dispatches locally; execute the workflow's actual release query with jq.
const cli = `gh() {
  if [ "$1" = api ]; then
    [ "\${API_ERROR:-0}" = 0 ] || return "$API_ERROR"
    [ "$2" = --paginate ] && [ "$3" = --slurp ]
    [ "$4" = "repos/$GITHUB_REPOSITORY/releases?per_page=100" ]
    [ "$#" -eq 4 ]
    printf '%s' "$RELEASE_PAGES"
  else
    printf '%s\\n' "$@"
  fi
}
`;
function execute(step: Step, env: Record<string, string>) {
  return spawnSync(
    "bash",
    ["--noprofile", "--norc", "-euo", "pipefail", "-c", cli + step.run],
    {
      encoding: "utf8",
      env: {
        ...process.env,
        GITHUB_REPOSITORY: "oxface/gloaming",
        GITHUB_REF: "refs/heads/main",
        GITHUB_STEP_SUMMARY: "/dev/null",
        ...env,
      },
    },
  );
}
function assertDispatch(
  result: ReturnType<typeof execute>,
  file: string,
  tag: string,
) {
  assert.equal(
    result.status,
    0,
    result.stderr || result.error?.message || "Dispatch shell failed",
  );
  assert.deepEqual(result.stdout.trim().split("\n"), [
    "workflow",
    "run",
    file,
    "--repo",
    "oxface/gloaming",
    "--ref",
    tag,
    "-f",
    "publish=true",
  ]);
}

test("automatic and manual entry points use main without registry authority", () => {
  assert.deepEqual(Object.keys(automatic.on), ["push"]);
  assert.equal(
    automaticJob.steps.find((step) => step.id === "release")?.if,
    undefined,
  );
  assert.deepEqual(Object.keys(manual.on), ["workflow_dispatch"]);
  assert.deepEqual(manual.on.workflow_dispatch!.inputs!.component, {
    description: "Packages to publish",
    type: "choice",
    options: ["both", "nuget", "npm"],
    default: "both",
    required: true,
  });
  for (const job of [automaticJob, manualJob]) {
    assert.match(job.if, /github.repository == 'oxface\/gloaming'/);
    assert.match(job.if, /github.ref == 'refs\/heads\/main'/);
    assert.equal(job.permissions.actions, "write");
    assert.equal(job.permissions["id-token"], undefined);
    assert.equal(job.environment, undefined);
  }
  assert.equal(manualJob.permissions.contents, "read");
});

const release = (tag: string, date: string, extra = {}) => ({
  tag_name: tag,
  published_at: date,
  draft: false,
  prerelease: false,
  ...extra,
});
for (const [component, file, prefix, outputPrefix] of [
  ["nuget", "release.yml", "gloaming-v", ""],
  [
    "npm",
    "release-skills.yml",
    "modular-monolith-patterns-v",
    "modular-monolith-patterns--",
  ],
]) {
  const automaticStep = automaticJob.steps.find(
    (step) => step.id === component,
  )!;
  const manualStep = manualJob.steps.find((step) => step.id === component)!;
  const output = (name: string) =>
    outputPrefix
      ? `steps.release.outputs['${outputPrefix}${name}']`
      : `steps.release.outputs.${name}`;
  const pages = JSON.stringify([
    [
      release(`${prefix}0.1.0`, "2026-11-01T00:00:00Z"),
      release(`${prefix}0.4.0`, "2026-11-25T00:00:00Z", { draft: true }),
      release(`${prefix}0.3.0-beta.1`, "2026-11-24T00:00:00Z", {
        prerelease: true,
      }),
      release("another-component-v1.0.0", "2026-11-26T00:00:00Z"),
    ],
    [release(`${prefix}0.2.1`, "2026-11-20T00:00:00Z")],
  ]);

  test(`${component} automatic publication uses only its newly created release tag`, () => {
    assert.equal(
      automaticStep.if,
      `\${{ !cancelled() && ${output("release_created")} == 'true' }}`,
    );
    assert.deepEqual(automaticStep.env, {
      GH_TOKEN: "${{ github.token }}",
      RELEASE_TAG: `\${{ ${output("tag_name")} }}`,
    });
    assertDispatch(
      execute(automaticStep, { RELEASE_TAG: `${prefix}0.2.1` }),
      file!,
      `${prefix}0.2.1`,
    );
  });

  test(`${component} blank version selects its latest stable release across pages`, () => {
    assert.equal(
      manualStep.if,
      `\${{ !cancelled() && (inputs.component == 'both' || inputs.component == '${component}') }}`,
    );
    assert.deepEqual(manualStep.env, {
      VERSION: `\${{ inputs.${component}_version }}`,
    });
    assertDispatch(
      execute(manualStep, { VERSION: "", RELEASE_PAGES: pages }),
      file!,
      `${prefix}0.2.1`,
    );
  });

  test(`${component} explicit version selects that tag without looking up latest`, () => {
    assertDispatch(
      execute(manualStep, { VERSION: "0.1.0", API_ERROR: "17" }),
      file!,
      `${prefix}0.1.0`,
    );
  });

  test(`${component} missing releases or a failed lookup cannot start publication`, () => {
    const missing = execute(manualStep, { VERSION: "", RELEASE_PAGES: "[[]]" });
    assert.equal(missing.status, 1, missing.stderr);
    assert.match(missing.stdout, /::error::No stable/);
    assert(!missing.stdout.includes("publish=true"));
    const failed = execute(manualStep, { VERSION: "", API_ERROR: "17" });
    assert.equal(failed.status, 17, failed.stderr);
    assert.equal(failed.stdout, "");
  });
}
