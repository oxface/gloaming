import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import {
  chmodSync,
  mkdirSync,
  mkdtempSync,
  readFileSync,
  rmSync,
  writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import test, { type TestContext } from "node:test";

const script = fileURLToPath(new URL("../release/release.sh", import.meta.url));

// Runs a release.sh command with a stub `gh` that logs its arguments to $CALLS and runs the
// given Bash body, as a workflow step would with its environment.
function release(context: TestContext, gh: string) {
  const scratch = mkdtempSync(join(tmpdir(), "release-script-"));
  context.after(() => rmSync(scratch, { recursive: true, force: true }));
  mkdirSync(join(scratch, "bin"));
  writeFileSync(
    join(scratch, "bin", "gh"),
    `#!/usr/bin/env bash\nprintf '%s\\n' "$*" >> "$CALLS"\n${gh}\n`,
  );
  chmodSync(join(scratch, "bin", "gh"), 0o755);
  const file = (name: string) => join(scratch, name);
  return (command: string, env: Record<string, string>) => {
    for (const name of ["output", "summary", "calls"])
      writeFileSync(file(name), "");
    const result = spawnSync(script, [command], {
      env: {
        PATH: `${file("bin")}:${process.env.PATH}`,
        GITHUB_REPOSITORY: "oxface/gloaming",
        GITHUB_OUTPUT: file("output"),
        GITHUB_STEP_SUMMARY: file("summary"),
        CALLS: file("calls"),
        ...env,
      },
      encoding: "utf8",
    });
    const read = (name: string) => readFileSync(file(name), "utf8");
    return { ...result, output: read("output"), calls: read("calls") };
  };
}

test("select accepts only created or requested stable tags of commits on main", (context) => {
  const sha = "a".repeat(40);
  const run = release(
    context,
    `case "$2" in
  repos/oxface/gloaming/git/ref/tags/*) printf '%s\\n' "$TAG_SHA" ;;
  "repos/oxface/gloaming/compare/main...$TAG_SHA") printf '%s\\n' "$COMPARE" ;;
  *) exit 98 ;;
esac`,
  );
  const select = (env: Record<string, string>) =>
    run("select", {
      GITHUB_EVENT_NAME: "push",
      REQUESTED_TAG: "",
      NUGET_CREATED_TAG: "",
      NPM_CREATED_TAG: "",
      TAG_SHA: sha,
      COMPARE: "identical",
      ...env,
    });

  const quiet = select({});
  assert.equal(quiet.status, 0, quiet.stderr);
  assert.equal(quiet.output, "");

  const grouped = select({
    NUGET_CREATED_TAG: "gloaming-v0.1.3",
    NPM_CREATED_TAG: "modular-monolith-patterns-v0.2.0",
  });
  assert.equal(grouped.status, 0, grouped.stderr);
  assert.equal(
    grouped.output,
    `nuget_tag=gloaming-v0.1.3\nnuget_version=0.1.3\nnuget_sha=${sha}\n` +
      `npm_tag=modular-monolith-patterns-v0.2.0\nnpm_version=0.2.0\nnpm_sha=${sha}\n`,
  );

  // A recovery dispatch publishes only the requested tag.
  const recovery = select({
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
        GITHUB_EVENT_NAME: "workflow_dispatch",
        REQUESTED_TAG: "gloaming-vx-v0.1.3",
      },
      "does not name a stable version",
    ],
    [
      {
        GITHUB_EVENT_NAME: "workflow_dispatch",
        REQUESTED_TAG: "modular-monolith-patterns-v0.1.0-v0.2.0",
      },
      "does not name a stable version",
    ],
    [
      { NUGET_CREATED_TAG: "gloaming-v0.1.3", TAG_SHA: "" },
      "is not a lightweight tag of a commit",
    ],
    [
      { NUGET_CREATED_TAG: "gloaming-v0.1.3", COMPARE: "diverged" },
      "does not point to a commit on main",
    ],
  ] as const) {
    const rejected = select(env);
    assert.equal(
      rejected.status,
      1,
      `${JSON.stringify(env)} ${rejected.stderr}`,
    );
    assert.match(rejected.stdout, new RegExp(message));
    assert.equal(rejected.output, "");
  }
});

test("announce publishes a draft only after its registry upload succeeded", (context) => {
  const run = release(context, `[[ "$1 $3" != "release $FAILING" ]]`);
  const env = {
    NUGET_TAG: "gloaming-v0.1.3",
    NPM_TAG: "modular-monolith-patterns-v0.2.0",
    NUGET_RESULT: "success",
    NPM_RESULT: "success",
    FAILING: "",
  };
  const edit = (tag: string, latest: boolean) =>
    `release edit ${tag} --repo oxface/gloaming --draft=false --latest=${latest}\n`;
  const npm = edit("modular-monolith-patterns-v0.2.0", false);
  const nuget = edit("gloaming-v0.1.3", true);

  const both = run("announce", env);
  assert.equal(both.status, 0, both.stderr);
  assert.equal(both.calls, npm + nuget);

  const failed = run("announce", { ...env, NUGET_RESULT: "failure" });
  assert.equal(failed.status, 1, failed.stderr);
  assert.match(failed.stdout, /gloaming-v0\.1\.3 stays a draft/);
  assert.equal(failed.calls, npm);

  // A failed edit fails the step without skipping the other release.
  const refused = run("announce", {
    ...env,
    FAILING: "modular-monolith-patterns-v0.2.0",
  });
  assert.equal(refused.status, 1, refused.stderr);
  assert.equal(refused.calls, npm + nuget);

  const none = run("announce", { ...env, NUGET_TAG: "", NPM_TAG: "" });
  assert.equal(none.status, 0, none.stderr);
  assert.equal(none.calls, "");
});
