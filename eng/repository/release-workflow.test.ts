import assert from "node:assert/strict";
import { execFileSync, spawnSync } from "node:child_process";
import {
  mkdirSync,
  mkdtempSync,
  readdirSync,
  readFileSync,
  rmSync,
  writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import test from "node:test";
import { load } from "js-yaml";

const root = resolve(import.meta.dirname, "../..");
const workflows = new URL("../../.github/workflows/", import.meta.url);

type Step = {
  id?: string;
  name?: string;
  uses?: string;
  with?: Record<string, string>;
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

// One rule for every container image that a workflow or a test starts: a readable tag plus the
// image index digest, so the runtime pulls the same image even if the tag moves.
test("workflows and tests pin every container image to a digest", () => {
  const pinned = /^[^\s@]+:[^\s@]+@sha256:[0-9a-f]{64}$/;
  const references: { where: string; reference: string }[] = [];
  const image = (container: Container) =>
    typeof container === "string" ? container : container.image;
  const files = readdirSync(workflows).filter((file) => file.endsWith(".yml"));
  for (const file of files)
    for (const [id, job] of Object.entries(read(file).jobs)) {
      const containers = [job.container, ...Object.values(job.services ?? {})];
      for (const container of containers) {
        const reference = container && image(container);
        if (reference) references.push({ where: `${file} ${id}`, reference });
      }
    }

  // Testcontainers module builders take the image as their first argument. A generic
  // ContainerBuilder takes it there too, or names it with WithImage after an empty argument list.
  // An Aspire resource's tag must be followed by its digest. Arguments must be literals, so that
  // this check can read them.
  const violations: string[] = [];
  const sources = execFileSync("git", ["ls-files", "-z", "*.cs"], {
    cwd: root,
    encoding: "utf8",
  });
  for (const file of sources.split("\0").filter(Boolean)) {
    const text = readFileSync(join(root, file), "utf8");
    const calls = [...text.matchAll(/^using Testcontainers\.(\w+);/gm)].map(
      ([, module]) => [`new ${module}Builder`, `new\\s+${module}Builder`],
    );
    calls.push(
      ["new ContainerBuilder", "new\\s+ContainerBuilder(?!\\s*\\(\\s*\\))"],
      ["WithImage", "\\.WithImage"],
    );
    for (const [call, pattern] of calls)
      for (const [, literal] of text.matchAll(
        new RegExp(`${pattern}\\s*\\(\\s*(?:"([^"]*)")?`, "g"),
      ))
        if (literal === undefined)
          violations.push(`${file} ${call}: no literal image reference`);
        else references.push({ where: `${file} ${call}`, reference: literal });
    for (const [, tag, digest] of text.matchAll(
      /\.WithImageTag\(\s*(?:"([^"]*)"\s*\))?(?:\s*\.WithImageSHA256\(\s*"([^"]*)"\s*\))?/g,
    ))
      if (tag === undefined || !/^[0-9a-f]{64}$/.test(digest ?? ""))
        violations.push(
          `${file} WithImageTag("${tag}"): no literal tag followed by WithImageSHA256`,
        );
  }

  const versions = new Map<string, Set<string>>();
  for (const { where, reference } of references) {
    if (!pinned.test(reference)) violations.push(`${where}: ${reference}`);
    const name = reference.split(/[:@]/)[0]!;
    versions.set(name, (versions.get(name) ?? new Set()).add(reference));
  }
  for (const [name, set] of versions)
    if (set.size > 1)
      violations.push(
        `${name} has ${set.size} references: ${[...set].join(", ")}`,
      );
  assert(references.length > 0);
  assert.deepEqual(violations, []);
});

test("release selection and announcement run the release script", () => {
  // Each job checks out the script from the workflow's commit before running it.
  const runsScript = (job: Job, command: string) => {
    const steps = job.steps ?? [];
    const checkout = steps.findIndex((s) =>
      s.uses?.startsWith("actions/checkout@"),
    );
    const script = steps.findIndex(
      (s) => s.run === `eng/release/release.sh ${command}`,
    );
    assert(checkout >= 0 && checkout < script, command);
    assert.equal(
      steps[checkout]!.with?.["sparse-checkout"],
      "eng/release/release.sh",
    );
  };
  const select = release.jobs.select!;
  assert.equal(select.needs, "release-please");
  assert.deepEqual(select.permissions, { contents: "read" });
  assert.match(select.if ?? "", /!cancelled\(\)/);
  assert.match(select.if ?? "", /needs\.release-please\.result == 'skipped'/);
  runsScript(select, "select");
  const announce = release.jobs.announce!;
  assert.deepEqual(announce.needs, ["select", "publish-nuget"]);
  runsScript(announce, "announce");
});

test("the release publishes only the NuGet packages", () => {
  assert.deepEqual(Object.keys(release.jobs), [
    "release-please",
    "select",
    "nuget",
    "publish-nuget",
    "announce",
  ]);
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
