import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { readFileSync } from "node:fs";
import test from "node:test";
import { load } from "js-yaml";

type Step = {
  id: string;
  if?: string;
  env?: Record<string, string>;
  run?: string;
};
const workflow = load(
  readFileSync(
    new URL("../../.github/workflows/release-please.yml", import.meta.url),
    "utf8",
  ),
) as {
  jobs: {
    propose: {
      if: string;
      permissions: Record<string, string>;
      environment?: string;
      steps: Step[];
    };
  };
};
const job = workflow.jobs.propose;

test("only the main controller dispatches released components, without registry authority", () => {
  assert.match(job.if, /github.repository == 'oxface\/gloaming'/);
  assert.match(job.if, /github.ref == 'refs\/heads\/main'/);
  assert.equal(job.permissions.actions, "write");
  assert.equal(job.permissions["id-token"], undefined);
  assert.equal(job.environment, undefined);
  assert.equal(
    job.steps.find((step) => step.id === "release")?.if,
    "inputs.nuget_version == '' && inputs.npm_version == ''",
  );
});

for (const [component, workflowFile, prefix, outputPrefix] of [
  ["nuget", "release.yml", "gloaming-v", ""],
  [
    "npm",
    "release-skills.yml",
    "modular-monolith-patterns-v",
    "modular-monolith-patterns--",
  ],
]) {
  const step = job.steps.find((step) => step.id === component)!;
  const output = (name: string) =>
    outputPrefix
      ? `steps.release.outputs['${outputPrefix}${name}']`
      : `steps.release.outputs.${name}`;

  test(`${component} dispatch uses its release signal and tag, or an explicit existing version`, () => {
    assert.equal(
      step.if,
      `\${{ !cancelled() && (${output("release_created")} == 'true' || inputs.${component}_version != '') }}`,
    );
    assert.deepEqual(step.env, {
      GH_TOKEN: "${{ github.token }}",
      RELEASE_TAG: `\${{ ${output("tag_name")} }}`,
      VERSION: `\${{ inputs.${component}_version }}`,
    });

    // Run the actual workflow shell with a recording CLI instead of contacting GitHub.
    // The controller runs on main; the receiver must run on the component's exact tag.
    for (const [version, releaseTag, expectedTag] of [
      ["", `${prefix}0.2.1`, `${prefix}0.2.1`],
      ["0.1.0", "", `${prefix}0.1.0`],
    ]) {
      const result = spawnSync(
        "bash",
        [
          "--noprofile",
          "--norc",
          "-euo",
          "pipefail",
          "-c",
          `gh() { printf '%s\\n' "$@"; }\n${step.run}`,
        ],
        {
          encoding: "utf8",
          env: {
            ...process.env,
            GITHUB_REPOSITORY: "oxface/gloaming",
            GITHUB_REF: "refs/heads/main",
            VERSION: version!,
            RELEASE_TAG: releaseTag!,
          },
        },
      );
      assert.equal(
        result.status,
        0,
        result.stderr || result.error?.message || "Dispatch shell failed",
      );
      assert.deepEqual(result.stdout.trim().split("\n"), [
        "workflow",
        "run",
        workflowFile,
        "--repo",
        "oxface/gloaming",
        "--ref",
        expectedTag,
        "-f",
        "publish=true",
      ]);
    }
  });
}
