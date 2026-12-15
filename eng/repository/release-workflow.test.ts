import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import {
  mkdirSync,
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

type Step = {
  id?: string;
  name?: string;
  uses?: string;
  env?: Record<string, string>;
  run?: string;
};
type Container = string | { image?: string };
type Job = {
  needs?: string | string[];
  if?: string;
  name?: string;
  uses?: string;
  with?: Record<string, unknown>;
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

// Runs a publishing job's only shell step with stub commands in a scratch RUNNER_TEMP.
function publishing(
  context: { after: (fn: () => void) => void },
  job: string,
  files: readonly string[],
) {
  const scripts = (release.jobs[job]?.steps ?? []).flatMap((step) =>
    step.run ? [step.run] : [],
  );
  assert.equal(scripts.length, 1, job);
  const scratch = mkdtempSync(join(tmpdir(), "release-publishing-"));
  context.after(() => rmSync(scratch, { recursive: true, force: true }));
  mkdirSync(join(scratch, "packages"));
  for (const file of files) writeFileSync(join(scratch, "packages", file), "");
  const calls = join(scratch, "calls");
  return {
    packages: join(scratch, "packages"),
    run: (stubs: string, env: Record<string, string>) => {
      writeFileSync(calls, "");
      const result = bash(
        stubs + scripts[0],
        { RUNNER_TEMP: scratch, CALLS: calls, ...env },
        scratch,
      );
      return { ...result, calls: readFileSync(calls, "utf8") };
    },
  };
}

test("NuGet publishing pushes each package and fails on a duplicate", (context) => {
  const { packages, run } = publishing(context, "publish-nuget", [
    "Gloaming.A.0.1.3.nupkg",
    "Gloaming.A.0.1.3.snupkg",
    "Gloaming.B.0.1.3.nupkg",
    "Gloaming.B.0.1.3.snupkg",
  ]);
  // NuGet answers 409 Conflict for the DUPLICATE package.
  const dotnet = `dotnet() {
  printf '%s\\n' "$*" >> "$CALLS"
  [[ "\${3##*/}" != "$DUPLICATE" ]]
}
`;
  const push = (id: string) =>
    `nuget push ${packages}/${id}.0.1.3.nupkg ` +
    "--source https://api.nuget.org/v3/index.json --api-key key\n";

  const pushed = run(dotnet, { NUGET_API_KEY: "key", DUPLICATE: "" });
  assert.equal(pushed.status, 0, pushed.stderr);
  assert.equal(pushed.calls, push("Gloaming.A") + push("Gloaming.B"));

  const duplicate = run(dotnet, {
    NUGET_API_KEY: "key",
    DUPLICATE: "Gloaming.A.0.1.3.nupkg",
  });
  assert.notEqual(duplicate.status, 0);
  assert.equal(duplicate.calls, push("Gloaming.A"));
});

test("npm publishing fails on a listed version and publishes an absent one", (context) => {
  const { packages, run } = publishing(context, "publish-npm", [
    "oxface-modular-monolith-patterns-0.2.0.tgz",
  ]);
  // npm view prints a listed version and fails with E404 for an absent one.
  const npm = `npm() {
  printf '%s\\n' "$*" >> "$CALLS"
  case "$1" in
    view) [[ -n "$LISTED" ]] || { printf 'npm error code E404\\n' >&2; return 1; }; printf '%s\\n' "$LISTED" ;;
    publish) ;;
    *) return 97 ;;
  esac
}
`;
  const sha = "a".repeat(40);
  const env = { VERSION: "0.2.0", RELEASE_SHA: sha, GITHUB_SHA: sha };
  const view = "view @oxface/modular-monolith-patterns@0.2.0 version\n";

  const published = run(npm, { ...env, LISTED: "" });
  assert.equal(published.status, 0, published.stderr);
  assert.equal(
    published.calls,
    view +
      `publish ${packages}/oxface-modular-monolith-patterns-0.2.0.tgz ` +
      "--access public --provenance --ignore-scripts --registry https://registry.npmjs.org\n",
  );

  const listed = run(npm, { ...env, LISTED: "0.2.0" });
  assert.equal(listed.status, 1, listed.stderr);
  assert.match(listed.stdout, /0\.2\.0 is already published/);
  assert.equal(listed.calls, view);

  // Provenance would name this run's commit rather than the tag commit.
  const later = run(npm, { ...env, LISTED: "", GITHUB_SHA: "b".repeat(40) });
  assert.equal(later.status, 1, later.stderr);
  assert.match(later.stdout, /not the tag commit/);
  assert.equal(later.calls, view);
});

test("a GitHub Release leaves draft only after its publishing job succeeded", (context) => {
  assert.deepEqual(release.jobs.announce?.needs, [
    "select",
    "publish-nuget",
    "publish-npm",
  ]);
  const { run } = publishing(context, "announce", []);
  const gh = `gh() { printf '%s\\n' "$*" >> "$CALLS"; }\n`;
  const env = {
    NUGET_TAG: "gloaming-v0.1.3",
    NPM_TAG: "modular-monolith-patterns-v0.2.0",
  };
  const edit = (tag: string, latest: boolean) =>
    `release edit ${tag} --repo oxface/gloaming --draft=false --latest=${latest}\n`;

  const both = run(gh, {
    ...env,
    NUGET_RESULT: "success",
    NPM_RESULT: "success",
  });
  assert.equal(both.status, 0, both.stderr);
  assert.equal(
    both.calls,
    edit("modular-monolith-patterns-v0.2.0", false) +
      edit("gloaming-v0.1.3", true),
  );

  const failed = run(gh, {
    ...env,
    NUGET_RESULT: "failure",
    NPM_RESULT: "success",
  });
  assert.equal(failed.status, 1, failed.stderr);
  assert.match(failed.stdout, /gloaming-v0\.1\.3 stays a draft/);
  assert.equal(failed.calls, edit("modular-monolith-patterns-v0.2.0", false));
});

const ci = read("ci.yml");

// A stand-in for GitHub's expression engine, enough for the job conditions and gate inputs
// below: a missing property is null, and startsWith (case-insensitive) and always behave as on
// GitHub. Comparisons use JavaScript ==, which matches GitHub's for the operands they compare.
function evaluate(text: string, context: object): unknown {
  const expression = /^\$\{\{([\s\S]*)\}\}$/.exec(text.trim())?.[1];
  if (expression === undefined) return text;
  const body = expression.replaceAll(
    /\b(github|needs)((?:\.\w+)+)/g,
    (_, name: string, path: string) =>
      `context.${name}${path.replaceAll(".", "?.")}`,
  );
  const startsWith = (value: unknown, prefix: string) =>
    String(value ?? "")
      .toLowerCase()
      .startsWith(prefix.toLowerCase());
  return new Function("context", "startsWith", "always", `return (${body});`)(
    context,
    startsWith,
    () => true,
  );
}

// ADR 0039: every validated run tests every Fast and Library project; nothing selects a subset
// by comparing with a base commit.
test("the tests job runs every Fast and Library test without a comparison base", () => {
  const tests = ci.jobs.tests;
  assert(tests, "ci.yml has no tests job");
  const runs = (tests.steps ?? []).flatMap((step) =>
    step.run ? [step.run] : [],
  );
  assert(
    runs.some((run) =>
      run.includes("npm run nx -- run-many -t test --exclude='*.SystemTests'"),
    ),
    runs.join("\n"),
  );
  assert.doesNotMatch(JSON.stringify(tests), /affected|nx-set-shas|BASE/);
});

// ADR 0039 and 0038: every validated run packs the libraries and runs PackageSmoke on the
// archives, and a release publishes only archives that passed the smoke.
test("validated runs and releases smoke-test the NuGet archives they pack", () => {
  const packages = "./.github/workflows/nuget-packages.yml";
  const smoke = read("nuget-packages.yml").jobs.verify;
  assert.deepEqual([smoke?.needs, smoke?.if], ["pack", "inputs.verify"]);
  assert.equal(ci.jobs.packages?.uses, packages);
  assert.equal(ci.jobs.packages?.with?.verify, true);
  assert.equal(ci.jobs.packages?.if, ci.jobs.tests?.if);
  assert.equal(release.jobs.nuget?.uses, packages);
  assert.equal(release.jobs.nuget?.with?.verify, true);
  assert.deepEqual(release.jobs["publish-nuget"]?.needs, ["select", "nuget"]);
  assert.equal(
    release.jobs["publish-nuget"]?.if,
    "needs.nuget.result == 'success'",
  );
});

// Merging a release PR publishes (docs/releases.md), so its required check passes only after
// the Wholesale system tests, whatever suffix Release Please gives the branch.
test("Repository integrity passes a Release Please PR only after the Wholesale system tests", (context) => {
  const gate = ci.jobs.repository?.steps?.find(
    (s) => s.name === "Require every job to pass",
  );
  assert(gate?.run && gate.env, "ci.yml repository job has no gate step");
  const scratch = mkdtempSync(join(tmpdir(), "ci-gate-"));
  context.after(() => rmSync(scratch, { recursive: true, force: true }));

  const pullRequest = (
    ref: string,
    { repository = "oxface/gloaming", draft = false, state = "open" } = {},
  ) => ({
    event_name: "pull_request",
    repository: "oxface/gloaming",
    event: {
      pull_request: {
        draft,
        state,
        base: { ref: "main" },
        head: { ref, repo: { full_name: repository } },
      },
    },
  });
  const release = "release-please--branches--main";
  const ordinary = ["checks", "tests", "packages", "repository"];
  const validated = ["checks", "tests", "packages", "wholesale", "repository"];
  // [case, event context, jobs that run, jobs the gate requires to succeed]. A fork's release
  // branch runs no Wholesale system tests, so it never passes its gate.
  const always = ["checks", "tests", "packages"];
  const cases: [string, object, string[], string[]?][] = [
    [
      "main push",
      { event_name: "push", repository: "oxface/gloaming", event: {} },
      ordinary,
      always,
    ],
    ["ordinary PR", pullRequest("fix/validation"), ordinary, always],
    ["draft PR", pullRequest("fix/validation", { draft: true }), []],
    // A closed PR still receives `edited`.
    ["closed PR", pullRequest("fix/validation", { state: "closed" }), []],
    ["release PR", pullRequest(release), validated, [...always, "wholesale"]],
    ["draft release PR", pullRequest(release, { draft: true }), []],
    ["closed release PR", pullRequest(release, { state: "closed" }), []],
    [
      "component release PR",
      pullRequest(`${release}--components--gloaming`),
      validated,
      [...always, "wholesale"],
    ],
    [
      "fork with a release branch name",
      pullRequest(release, { repository: "fork/gloaming" }),
      ordinary,
      [...always, "wholesale"],
    ],
  ];
  assert.deepEqual(
    cases.map(([name, github]) => [
      name,
      Object.keys(ci.jobs).filter(
        (job) => evaluate(ci.jobs[job]!.if!, { github }) === true,
      ),
    ]),
    cases.map(([name, , runs]) => [name, runs]),
  );
  // GitHub reports a skipped job as passing, so a gate that does not run must report under
  // another name than the required check.
  const integrity = "Repository integrity";
  assert.deepEqual(
    cases.map(([name, github]) => [
      name,
      evaluate(ci.jobs.repository!.name!, { github }),
    ]),
    cases.map(([name, , runs]) => [
      name,
      runs.includes("repository") ? integrity : `${integrity} (deferred)`,
    ]),
  );
  // All jobs succeeding, then each job alone with every other result.
  const outcomes = ["failure", "cancelled", "skipped"];
  const gated = [ci.jobs.repository!.needs ?? []].flat();
  assert.deepEqual(gated, ["checks", "tests", "packages", "wholesale"]);
  const succeeded = Object.fromEntries(gated.map((job) => [job, "success"]));
  const combinations: Record<string, string>[] = [
    succeeded,
    ...gated.flatMap((job) =>
      outcomes.map((outcome) => ({ ...succeeded, [job]: outcome })),
    ),
  ];
  for (const [name, github, , required] of cases) {
    if (required === undefined) continue;
    for (const results of combinations) {
      const needs = Object.fromEntries(
        Object.entries(results).map(([job, result]) => [job, { result }]),
      );
      const env = Object.fromEntries(
        Object.entries(gate.env!).map(([key, value]) => [
          key,
          String(evaluate(value, { github, needs })),
        ]),
      );
      const passes: boolean = required.every(
        (job) => results[job] === "success",
      );
      const result = bash(gate.run!, env, scratch);
      assert.equal(
        result.status,
        passes ? 0 : 1,
        `${name}: ${JSON.stringify(results)}\n${result.stdout}`,
      );
    }
  }
});

// A published package ID cannot be deleted, and the release pushes every packed archive.
test("the NuGet pack ships exactly each src package with its symbols", (context) => {
  const script = read("nuget-packages.yml").jobs.pack?.steps?.find(
    (s) => s.name === "Require exactly the shipping packages and their symbols",
  )?.run;
  assert(script, "nuget-packages.yml pack job has no package set step");
  const scratch = mkdtempSync(join(tmpdir(), "nuget-packages-"));
  context.after(() => rmSync(scratch, { recursive: true, force: true }));
  for (const project of [
    "src/Gloaming.A/Gloaming.A/Gloaming.A.csproj",
    "src/Gloaming.A/Gloaming.A.Extra/Gloaming.A.Extra.csproj",
    "src/Gloaming.A/tests/A.Tests/A.Tests.csproj",
    "tests/Support/Fixture/TestSupport.Fixture.csproj",
  ]) {
    mkdirSync(join(scratch, project, ".."), { recursive: true });
    writeFileSync(join(scratch, project), "<Project />");
  }
  const packages = join(scratch, "packages");
  const pack = (files: string[]) => {
    rmSync(packages, { recursive: true, force: true });
    mkdirSync(packages);
    for (const file of files) writeFileSync(join(packages, file), "");
    return bash(
      `cd "$ROOT"\n${script}`,
      { ROOT: scratch, RUNNER_TEMP: scratch, VERSION: "0.4.0" },
      scratch,
    );
  };
  const shipping = [
    "Gloaming.A.0.4.0.nupkg",
    "Gloaming.A.0.4.0.snupkg",
    "Gloaming.A.Extra.0.4.0.nupkg",
    "Gloaming.A.Extra.0.4.0.snupkg",
  ];

  const exact = pack(shipping);
  assert.equal(exact.status, 0, exact.stdout + exact.stderr);
  for (const files of [
    [...shipping, "TestSupport.Fixture.1.0.0.nupkg"],
    [...shipping, "A.Tests.1.0.0.nupkg", "A.Tests.1.0.0.snupkg"],
    shipping.filter((file) => file !== "Gloaming.A.Extra.0.4.0.snupkg"),
    shipping.filter((file) => !file.startsWith("Gloaming.A.Extra.")),
    shipping.map((file) => file.replace("0.4.0", "1.0.0")),
    [],
  ]) {
    const result = pack(files);
    assert.equal(result.status, 1, files.join(" "));
    assert.match(result.stdout, /::error::/);
  }
});
