import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { readFileSync } from "node:fs";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { load } from "js-yaml";

const root = new URL("../../", import.meta.url);

type Step = {
  name?: string;
  if?: string;
  env?: Record<string, string>;
  run?: string;
};
type Workflow = {
  on: { pull_request?: { types?: string[] } };
  jobs: Record<string, { steps?: Step[] }>;
};

const ci = load(
  readFileSync(new URL(".github/workflows/ci.yml", root), "utf8"),
) as Workflow;
const step = ci.jobs.checks?.steps?.find(
  (s) => s.name === "Check pull-request title as a squash subject",
);

// Runs the step as the runner does: Bash with errexit and pipefail, from the repository root,
// with the title and number only in the environment and no inherited npm configuration.
function lint(
  title: string,
): Promise<{ status: number | null; output: string }> {
  const env = Object.fromEntries(
    Object.entries(process.env).filter(([name]) => !/^npm_/i.test(name)),
  );
  const child = spawn(
    "bash",
    ["--noprofile", "--norc", "-eo", "pipefail", "-c", step!.run!],
    {
      cwd: fileURLToPath(root),
      env: { ...env, PR_TITLE: title, PR_NUMBER: "123" },
      stdio: ["ignore", "pipe", "pipe"],
    },
  );
  let output = "";
  child.stdout.setEncoding("utf8").on("data", (chunk) => (output += chunk));
  child.stderr.setEncoding("utf8").on("data", (chunk) => (output += chunk));
  return new Promise((resolve, reject) => {
    child.on("error", reject);
    child.on("close", (status) => resolve({ status, output }));
  });
}

test("the required checks job lints each pull-request title from the event", () => {
  // A retitle starts a new run, because a re-run reuses the event of the run it repeats.
  assert(ci.on.pull_request?.types?.includes("edited"));
  assert(step, "ci.yml checks job has no pull-request title step");
  assert.equal(step.if, "github.event_name == 'pull_request'");
  assert.deepEqual(step.env, {
    PR_TITLE: "${{ github.event.pull_request.title }}",
    PR_NUMBER: "${{ github.event.pull_request.number }}",
  });
  assert.doesNotMatch(
    step.run ?? "",
    /\$\{\{/,
    "the title reaches the shell only as data",
  );
});

test("a pull-request title passes only as a conventional squash subject", async () => {
  const accepted = [
    "fix(tooling): close HTML comments that end at their opener",
    "chore: release main",
    "chore(deps): Bump the npm group with 3 updates",
    // Dependabot titles name packages, paths and groups; a header has no length limit.
    "chore(deps-dev): Bump @types/node from 26.6.5 to 26.6.6 in /tools/repository in the repository-tools group",
    "chore(deps): Bump Microsoft.Extensions.Hosting and Microsoft.EntityFrameworkCore.Relational in /tests/Support in the runtime group",
  ];
  const rejected = [
    ["Chore/ci followups", "type-empty"],
    ["Fix: capitalized type", "type-case"],
    ["feature: unknown type", "type-enum"],
    // The number alone would otherwise fill the subject.
    ["fix:", "subject-empty"],
    ['ci followups"; exit 0; "$(true)', "type-empty"],
  ] as const;
  assert.equal(accepted[4]!.length, 130);

  const [passes, failures] = await Promise.all([
    Promise.all(accepted.map(lint)),
    Promise.all(rejected.map(([title]) => lint(title))),
  ]);
  passes.forEach(({ status, output }, index) => {
    assert.equal(status, 0, output);
    assert(output.includes(`${accepted[index]} (#123)`), output);
  });
  failures.forEach(({ status, output }, index) => {
    const [title, rule] = rejected[index]!;
    assert.equal(status, 1, `${title}\n${output}`);
    assert.match(output, new RegExp(`\\[${rule}\\]`));
  });
});
