import assert from "node:assert/strict";
import { execFileSync, spawnSync } from "node:child_process";
import { existsSync, mkdtempSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, resolve } from "node:path";
import test from "node:test";
import { load } from "js-yaml";
import picomatch from "picomatch";

const root = resolve(import.meta.dirname, "../..");
const read = (path: string) => readFileSync(resolve(root, path), "utf8");

test("release consumers and native publishers use separate jobs and the same-run artifact", () => {
  type Job = {
    needs?: string | string[];
    environment?: string;
    permissions: Record<string, string>;
    outputs?: Record<string, string>;
    steps: { run?: string; uses?: string; with?: Record<string, unknown> }[];
  };
  for (const [file, environment] of [
    ["release.yml", "nuget"],
    ["release-skills.yml", "npm"],
  ]) {
    const workflow = load(read(`.github/workflows/${file}`)) as {
      on: Record<string, { inputs: Record<string, unknown> }>;
      jobs: Record<string, Job>;
    };
    assert.deepEqual(Object.keys(workflow.on), ["workflow_dispatch"]);
    assert.deepEqual(Object.keys(workflow.on.workflow_dispatch!.inputs), [
      "publish",
    ]);
    assert.deepEqual(Object.keys(workflow.jobs), ["prepare", "publish"]);
    const { prepare, publish } = workflow.jobs;
    assert(prepare && publish);
    assert.equal(prepare.permissions.contents, "read");
    assert.equal(prepare.permissions["id-token"], undefined);
    assert.equal(prepare.environment, undefined);
    assert.equal(publish.needs, "prepare");
    assert.equal(publish.environment, environment);
    assert.equal(publish.permissions.contents, "read");
    assert.equal(publish.permissions["id-token"], "write");
    assert(
      !publish.steps.some((step) =>
        /npm (?:ci|install)|dotnet (?:run|build|pack)|run check/.test(
          step.run ?? "",
        ),
      ),
    );
    const download = publish.steps.find((step) =>
      step.uses?.startsWith("actions/download-artifact@"),
    );
    assert.equal(
      download?.with?.["artifact-ids"],
      "${{ needs.prepare.outputs.artifact-id }}",
    );
    assert.equal(download?.with?.["run-id"], undefined);
    for (const job of Object.values(workflow.jobs))
      for (const step of job.steps)
        if (step.uses) assert.match(step.uses, /@[0-9a-f]{40}$/);
  }
  const nuget = load(read(".github/workflows/release.yml")) as {
    jobs: Record<string, Job>;
  };
  const commands = nuget.jobs
    .prepare!.steps.map((step) => step.run ?? "")
    .join("\n");
  assert(commands.includes("dotnet pack Gloaming.slnx"));
  assert(
    commands.includes(
      'run verify -- --feed "$RUNNER_TEMP/packages" --version "$VERSION"',
    ),
  );
  assert(
    commands.includes(
      'run verify:kafka -- --feed "$RUNNER_TEMP/packages" --version "$VERSION"',
    ),
  );
});
const filters = load(read(".github/ci-paths.yml")) as Record<string, string[]>;
const { on: events, jobs } = load(read(".github/workflows/ci.yml")) as {
  on: Record<string, unknown>;
  jobs: Record<
    string,
    {
      name: string;
      needs?: string | string[];
      if?: string;
      outputs?: Record<string, string>;
      steps: { id?: string; env?: Record<string, string>; run?: string }[];
    }
  >;
};
function matches(lane: string, path: string): boolean {
  const patterns = filters[lane]!;
  return (
    picomatch(
      patterns.filter((p) => !p.startsWith("!")),
      { dot: true },
    )(path) &&
    !picomatch(
      patterns.filter((p) => p.startsWith("!")).map((p) => p.slice(1)),
      { dot: true },
    )(path)
  );
}

test("only environment-specific scopes remain and uncertain inputs retain full coverage", () => {
  assert.deepEqual(Object.keys(filters).sort(), [
    "kafka",
    "packages",
    "repository_dotnet",
    "shared",
    "unmapped",
  ]);
  for (const path of [
    "nx.json",
    "package-lock.json",
    "Directory.Packages.props",
    "future/build-input.json",
    "tests/future/input.json",
  ])
    assert(matches("shared", path) || matches("unmapped", path), path);
  assert(!matches("shared", "README.md"));
  assert(!matches("unmapped", "README.md"));
});

test("skill source has its packed consumer proof without forcing unrelated native suites", () => {
  for (const path of [
    "modular-monolith-patterns/src/cli.ts",
    "modular-monolith-patterns/eng/release.ts",
    "modular-monolith-patterns/package-lock.json",
  ]) {
    assert(!matches("unmapped", path));
    assert(!matches("shared", path));
    assert(!matches("repository_dotnet", path));
  }
  const proof = jobs.repository!.steps.find((step) =>
    step.run?.includes("npm --prefix modular-monolith-patterns run check"),
  );
  assert(
    proof,
    "Repository integrity must include the packed skill consumer proof.",
  );
  assert(
    !Object.hasOwn(proof, "if"),
    "The required repository check must exercise every skill change.",
  );
});

test("package artifacts and native Kafka inputs keep their separate proofs", () => {
  for (const path of [
    "src/Gloaming.Messaging/README.md",
    "src/Gloaming.Persistence/tests/Fixtures/JsonOwnership/previous.json",
    "src/Gloaming.Persistence/tests/Fixtures/RelationalOwnership/RelationalOwnershipJourney.cs",
    "src/Gloaming.Agents/tests/Fixtures/ReviewedAgent/ReviewedAgentJourney.cs",
    "src/Gloaming.Agents/tests/Fixtures/RetainedHistory/RetainedNativeHistory.json",
    "eng/release/verify.ts",
  ])
    assert(matches("packages", path), path);
  for (const path of [
    "modular-monolith-patterns/kafka.md",
    "eng/release/verify-kafka.ts",
    "src/Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore.Postgres/PostgresInbox.cs",
  ])
    assert(matches("kafka", path), path);
  assert(
    !matches(
      "kafka",
      "src/Gloaming.Evaluations/Gloaming.Evaluations/EvaluationRunner.cs",
    ),
  );
  const proxy = "eng/release/consumers/Kafka/BrokerProxy.cs";
  const proxyTest = "eng/release/tests/BrokerProxyTests.cs";
  assert(matches("repository_dotnet", proxy));
  assert(matches("kafka", proxy));
  assert(matches("repository_dotnet", proxyTest));
  assert(!matches("shared", proxyTest));
  assert(!matches("unmapped", proxyTest));
  assert(!matches("packages", proxyTest));
  assert(!matches("kafka", proxyTest));
});

function assertClosure(scope: string, start: string): void {
  const pending = [start];
  const seen = new Set<string>();
  while (pending.length) {
    const path = pending.pop()!;
    if (seen.has(path)) continue;
    seen.add(path);
    assert(matches(scope, path), path);
    assert(matches(scope, `${dirname(path)}/SelectionProbe.cs`), path);
    const source = read(path);
    const references = [
      ...source.matchAll(/<ProjectReference\b[^>]*Include="([^"]+)"/g),
    ];
    assert.equal(
      references.length,
      source.match(/<ProjectReference\b/g)?.length ?? 0,
    );
    for (const match of references) {
      assert(!/[$*;]/.test(match[1]!), `Unsupported reference: ${path}`);
      const dependency = resolve(
        root,
        dirname(path),
        match[1]!.replaceAll("\\", "/"),
      );
      pending.push(dependency.slice(root.length + 1));
    }
  }
}

test("Kafka scope covers the native libraries consumed through packages", () => {
  assertClosure(
    "kafka",
    "src/Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore.Postgres/Gloaming.Messaging.EntityFrameworkCore.Postgres.csproj",
  );
});

test("CI accepts an older successful ancestor and falls back for an unusable baseline", () => {
  const script = jobs.changes!.steps.find(({ id }) => id === "range")?.run;
  assert(script);
  const [head, previous] = execFileSync(
    "git",
    ["rev-list", "--first-parent", "-n", "2", "HEAD"],
    { cwd: root, encoding: "utf8" },
  )
    .trim()
    .split("\n");
  assert(head);
  const cases: [base: string, commit: string, output: string][] = [
    ["", head, ""],
    [head, head, ""],
    ["0".repeat(40), head, ""],
  ];
  if (previous)
    cases.push([previous, head, `base=${previous}\n`], [head, previous, ""]);

  const directory = mkdtempSync(resolve(tmpdir(), "gloaming-ci-base-"));
  try {
    const output = resolve(directory, "output");
    for (const [base, commit, expected] of cases) {
      rmSync(output, { force: true });
      const message = execFileSync("bash", ["-e", "-c", script], {
        cwd: root,
        encoding: "utf8",
        env: {
          ...process.env,
          CI_BASE: base,
          GITHUB_SHA: commit,
          GITHUB_OUTPUT: output,
        },
      });
      assert.equal(
        existsSync(output) ? readFileSync(output, "utf8") : "",
        expected,
      );
      if (!expected)
        assert.match(message, /Running all checks eligible for this event/);
    }
  } finally {
    rmSync(directory, { recursive: true, force: true });
  }
});

test("the scope summary and outputs agree on affected coverage and full fallbacks", () => {
  const script = jobs.changes!.steps.find(({ id }) => id === "plan")?.run;
  assert(script);
  const base = "b".repeat(40);
  const head = "a".repeat(40);
  const empty = {
    full: "false",
    repository_dotnet: "false",
    packages: "false",
    kafka: "false",
    runtime: "false",
  };
  const full = {
    full: "true",
    repository_dotnet: "true",
    packages: "true",
    kafka: "true",
    runtime: "true",
  };
  const cases: [NodeJS.ProcessEnv, typeof empty, string][] = [
    [{}, empty, "Changed paths and affected projects"],
    [
      { CI_REPOSITORY_DOTNET: "true", CI_RUNTIME: "true" },
      { ...empty, repository_dotnet: "true", runtime: "true" },
      "Changed paths and affected projects",
    ],
    [{ CI_BASE: "" }, full, "No usable comparison base"],
    [
      { CI_SHARED: "true" },
      full,
      "Shared build, project, or CI inputs changed",
    ],
    [{ CI_UNMAPPED: "true" }, full, "Unmapped paths changed"],
    [
      { GITHUB_EVENT_NAME: "workflow_dispatch", CI_BASE: "" },
      full,
      "Manual dispatch",
    ],
    [
      { GITHUB_EVENT_NAME: "push", CI_BASE: "" },
      { ...full, runtime: "false" },
      "No usable comparison base",
    ],
  ];

  const directory = mkdtempSync(resolve(tmpdir(), "gloaming-ci-scope-"));
  try {
    const output = resolve(directory, "output");
    const summary = resolve(directory, "summary");
    for (const [overrides, expected, reason] of cases) {
      rmSync(output, { force: true });
      rmSync(summary, { force: true });
      execFileSync("bash", ["-e", "-c", script], {
        cwd: root,
        env: {
          ...process.env,
          CI_BASE: base,
          CI_SHARED: "false",
          CI_UNMAPPED: "false",
          CI_REPOSITORY_DOTNET: "false",
          CI_PACKAGES: "false",
          CI_KAFKA: "false",
          CI_RUNTIME: "false",
          GITHUB_EVENT_NAME: "pull_request",
          ...overrides,
          GITHUB_SHA: head,
          GITHUB_OUTPUT: output,
          GITHUB_STEP_SUMMARY: summary,
        },
      });
      assert.deepEqual(
        Object.fromEntries(
          readFileSync(output, "utf8")
            .trim()
            .split("\n")
            .map((line) => line.split("=")),
        ),
        expected,
      );
      const report = readFileSync(summary, "utf8");
      assert(report.includes(reason), report);
      assert(
        report.includes(overrides.CI_BASE === "" ? "Base `unavailable`" : base),
        report,
      );
      assert(report.includes(head), report);
      assert(
        report.includes(`| Wholesale runtime | ${expected.runtime} |`),
        report,
      );
    }
  } finally {
    rmSync(directory, { recursive: true, force: true });
  }
});

test("drafts do not allocate CI runners or emit the required check name", () => {
  assert.deepEqual(events.pull_request, {
    types: [
      "opened",
      "reopened",
      "synchronize",
      "ready_for_review",
      "converted_to_draft",
    ],
  });
  assert.deepEqual(events.push, { branches: ["main"] });
  assert(Object.hasOwn(events, "workflow_dispatch"));
  const eligible =
    "github.event_name != 'pull_request' || github.event.pull_request.draft == false";
  assert.equal(jobs.changes?.if, `\${{ ${eligible} }}`);
  assert.equal(jobs.repository?.if, `\${{ !cancelled() && (${eligible}) }}`);
  assert.equal(
    jobs.repository?.name,
    "${{ github.event_name == 'pull_request' && github.event.pull_request.draft && 'Repository integrity (deferred)' || 'Repository integrity' }}",
  );
  assert.equal(jobs.pack?.needs, "changes");
});

test("the four CI checks share scope and Repository integrity depends on every proof", () => {
  assert.deepEqual(Object.keys(jobs).sort(), [
    "changes",
    "kafka",
    "pack",
    "packages",
    "repository",
    "runtime",
  ]);
  for (const name of ["kafka", "packages", "runtime"]) {
    assert.deepEqual(
      jobs[name]?.needs,
      name === "runtime" ? "changes" : ["changes", "pack"],
    );
    assert.equal(jobs[name]?.if, `needs.changes.outputs.${name} == 'true'`);
    assert.equal(
      jobs.changes?.outputs?.[name],
      `\${{ steps.plan.outputs.${name} }}`,
    );
  }

  const repository = jobs.repository!;
  assert.deepEqual(repository.needs, [
    "changes",
    "packages",
    "kafka",
    "runtime",
  ]);
  assert.equal(repository.steps[0]?.id, "gate");
  assert.deepEqual(repository.steps[0]?.env, {
    SCOPE_RESULT: "${{ needs.changes.result }}",
    PACKAGES_SELECTED: "${{ needs.changes.outputs.packages }}",
    PACKAGES_RESULT: "${{ needs.packages.result }}",
    KAFKA_SELECTED: "${{ needs.changes.outputs.kafka }}",
    KAFKA_RESULT: "${{ needs.kafka.result }}",
    RUNTIME_SELECTED: "${{ needs.changes.outputs.runtime }}",
    RUNTIME_RESULT: "${{ needs.runtime.result }}",
  });
});

test("Repository integrity fails on scope errors and unexpected proof statuses", () => {
  const script = jobs.repository!.steps[0]?.run;
  assert(script);
  const skipped = {
    SCOPE_RESULT: "success",
    PACKAGES_SELECTED: "false",
    PACKAGES_RESULT: "skipped",
    KAFKA_SELECTED: "false",
    KAFKA_RESULT: "skipped",
    RUNTIME_SELECTED: "false",
    RUNTIME_RESULT: "skipped",
  };
  const verify = (overrides: NodeJS.ProcessEnv, message?: string) => {
    const result = spawnSync("bash", ["-e", "-c", script], {
      cwd: root,
      encoding: "utf8",
      env: { ...process.env, ...skipped, ...overrides },
    });
    assert.ifError(result.error);
    assert.equal(result.status, message ? 1 : 0, result.stdout);
    if (message) assert(result.stdout.includes(message), result.stdout);
  };

  verify({});
  for (const result of ["failure", "cancelled", "skipped"])
    verify({ SCOPE_RESULT: result }, `CI scope was ${result}`);

  for (const proof of ["PACKAGES", "KAFKA", "RUNTIME"]) {
    const selected = `${proof}_SELECTED`;
    const status = `${proof}_RESULT`;
    verify({ [selected]: "true", [status]: "success" });
    for (const result of ["failure", "cancelled", "skipped"])
      verify(
        { [selected]: "true", [status]: result },
        `was ${result} (expected success)`,
      );
    verify({ [status]: "success" }, "was success (expected skipped)");
    verify({ [selected]: "" }, "Missing or invalid selection");
  }
});
