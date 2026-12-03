import assert from "node:assert/strict";
import {
  execFileSync,
  spawnSync,
  type SpawnSyncReturns,
} from "node:child_process";
import { existsSync, mkdtempSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, resolve } from "node:path";
import test from "node:test";
import { load } from "js-yaml";
import picomatch from "picomatch";

const root = resolve(import.meta.dirname, "../..");
const read = (path: string) => readFileSync(resolve(root, path), "utf8");

test("the browser command writes evidence to the directory retained after a failure", () => {
  const workflow = load(read(".github/workflows/wholesale-runtime.yml")) as {
    jobs: {
      runtime: {
        env?: Record<string, string>;
        steps: {
          name: string;
          env?: Record<string, string>;
          run?: string;
          with?: { path?: string };
        }[];
      };
    };
  };
  const job = workflow.jobs.runtime;
  const browser = job.steps.find((step) =>
    step.run?.includes("npm run test:browser"),
  );
  const evidence = job.steps.find(
    (step) => step.name === "Retain Wholesale runtime evidence",
  );
  assert(browser && evidence?.with?.path);
  assert.equal(
    browser.env?.WHOLESALE_RUNTIME_RESULTS ??
      job.env?.WHOLESALE_RUNTIME_RESULTS,
    evidence.with.path,
  );
  assert.match(browser.run ?? "", /--show-live-output/);
});

test("release consumers and native publishers use separate jobs and the same-run artifact", () => {
  type Job = {
    environment?: string;
    permissions: Record<string, string>;
    outputs?: Record<string, string>;
    steps: { run?: string; uses?: string; with?: Record<string, unknown> }[];
  };
  for (const [file, environment] of [
    ["release.yml", "nuget"],
    ["release-skills.yml", "npm"],
  ] as const) {
    const workflow = load(read(`.github/workflows/${file}`)) as {
      on: Record<string, { inputs: Record<string, unknown> }>;
      jobs: Record<string, Job>;
    };
    assert.deepEqual(Object.keys(workflow.on), ["workflow_call"]);
    assert.deepEqual(Object.keys(workflow.on.workflow_call!.inputs), [
      "version",
    ]);
    assert.deepEqual(Object.keys(workflow.jobs), ["prepare"]);
    const { prepare } = workflow.jobs;
    const release = load(read(".github/workflows/qualify-release.yml")) as {
      jobs: Record<string, Job>;
    };
    const publish = release.jobs[`publish_${environment}`];
    assert(prepare && publish);
    assert.equal(prepare.permissions.contents, "read");
    assert.equal(prepare.permissions["id-token"], undefined);
    assert.equal(prepare.environment, undefined);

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
      "${{ needs." + environment + ".outputs.artifact_id }}",
    );
    assert.equal(download?.with?.["digest-mismatch"], "error");
    assert.equal(download?.with?.["run-id"], undefined);
    for (const job of [prepare, publish])
      for (const step of job.steps ?? [])
        if (step.uses) assert.match(step.uses, /@[0-9a-f]{40}$/);
  }
  const nuget = load(read(".github/workflows/release.yml")) as {
    jobs: Record<string, Job>;
  };
  const commands = nuget.jobs
    .prepare!.steps.map((step) => step.run ?? "")
    .join("\n");
  const pack =
    'dotnet pack @eng/release/pack.rsp --output "$RUNNER_TEMP/packages" -p:GloamingReadmeRef="$GITHUB_SHA"';
  assert(commands.includes(pack));
  assert(read(".github/workflows/ci.yml").includes(pack));
  assert(
    commands.includes(
      'run verify:packages -- --feed "$RUNNER_TEMP/packages" --version "$VERSION"',
    ),
  );
  assert(
    commands.includes(
      'run verify:kafka -- --feed "$RUNNER_TEMP/packages" --version "$VERSION"',
    ),
  );
});
const filters = load(read(".github/ci-paths.yml")) as Record<string, string[]>;
type ValidationWorkflow = {
  on: Record<string, unknown>;
  permissions: Record<string, string>;
  concurrency?: unknown;
  jobs: Record<
    string,
    {
      name: string;
      needs?: string | string[];
      if?: string;
      outputs?: Record<string, string>;
      uses?: string;
      with?: Record<string, unknown>;
      steps: {
        id?: string;
        if?: string;
        env?: Record<string, string>;
        run?: string;
        with?: Record<string, unknown>;
      }[];
    }
  >;
};
const validationWorkflow = (file: string) =>
  load(read(`.github/workflows/${file}`)) as ValidationWorkflow;
const { on: events, jobs } = validationWorkflow("ci.yml");
const extended = validationWorkflow("extended-validation.yml");
const sharedChecks = validationWorkflow("repository-checks.yml");
const sharedRuntime = validationWorkflow("wholesale-runtime.yml");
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

test("shared build and unknown inputs remain visible to the fast baseline", () => {
  assert.deepEqual(Object.keys(filters).sort(), [
    "packages",
    "release_version",
    "repository_dotnet",
    "runtime",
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
  const proof = sharedChecks.jobs.checks!.steps.find((step) =>
    step.run?.includes("npm --prefix modular-monolith-patterns run check"),
  );
  assert(
    proof,
    "Repository integrity must include the packed skill consumer proof.",
  );
  const call = sharedChecks.on.workflow_call as {
    inputs: Record<string, { default?: boolean }>;
  };
  assert.equal(proof.if, "inputs.verify_skill");
  assert.equal(call.inputs.verify_skill?.default, true);
  assert.equal(jobs.checks?.with?.verify_skill, undefined);
  assert.equal(extended.jobs.checks?.with?.verify_skill, undefined);
});

test("package inputs select smoke packing and only host-sensitive paths select runtime", () => {
  for (const path of [
    "src/Gloaming.Messaging/README.md",
    "src/Gloaming.Persistence/tests/Fixtures/JsonOwnership/previous.json",
    "src/Gloaming.Persistence/tests/Fixtures/RelationalOwnership/RelationalOwnershipJourney.cs",
    "src/Gloaming.Agents/tests/Fixtures/ReviewedAgent/ReviewedAgentJourney.cs",
    "src/Gloaming.Agents/tests/Fixtures/RetainedHistory/RetainedNativeHistory.json",
    "eng/release/verify.ts",
    "modular-monolith-patterns/kafka.md",
    "eng/release/verify-kafka.ts",
    "src/Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore.Postgres/PostgresInbox.cs",
    "Directory.Packages.props",
  ])
    assert(matches("packages", path), path);
  for (const path of [
    "samples/Wholesale/AppHost/Program.cs",
    "samples/Wholesale/Api/Program.cs",
    "src/Gloaming.Tenancy/Gloaming.Tenancy/Tenant.cs",
    "aspire.config.json",
  ])
    assert(matches("runtime", path), path);
  for (const path of [
    "samples/Wholesale/AppHost/README.md",
    "samples/Wholesale/Worker/Broker/WorkflowBroker.cs",
    ".github/workflows/ci.yml",
    "package-lock.json",
  ])
    assert(!matches("runtime", path), path);
  const proxy = "eng/release/consumers/Kafka/BrokerProxy.cs";
  const proxyTest = "eng/release/tests/BrokerProxyTests.cs";
  assert(matches("repository_dotnet", proxy));
  assert(matches("packages", proxy));
  assert(matches("repository_dotnet", proxyTest));
  assert(!matches("shared", proxyTest));
  assert(!matches("unmapped", proxyTest));
  assert(!matches("packages", proxyTest));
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

test("package smoke covers the libraries consumed by Kafka", () => {
  assertClosure(
    "packages",
    "src/Gloaming.Messaging/Gloaming.Messaging.EntityFrameworkCore.Postgres/Gloaming.Messaging.EntityFrameworkCore.Postgres.csproj",
  );
});

test("CI accepts an older successful ancestor and falls back for an unusable baseline", () => {
  const lastGreen = jobs.changes!.steps.find(({ id }) => id === "last_green");
  assert.equal(lastGreen?.if, "github.event_name == 'push'");
  assert.equal(lastGreen?.with?.["workflow-id"], "ci.yml");
  assert.equal(lastGreen?.with?.["last-successful-event"], "push");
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

test("required CI selects full validation for release PRs and keeps other checks scoped", () => {
  const selector = jobs.changes!.steps.find(({ id }) => id === "plan");
  const classifier = jobs.changes!.steps.find(
    ({ id }) => id === "release_version",
  );
  assert.deepEqual(filters.release_version, ["src/Directory.Build.props"]);
  assert.equal(
    classifier?.if,
    "steps.filter.outputs.release_version == 'true'",
  );
  assert.equal(classifier?.env?.CI_BASE, "${{ steps.range.outputs.base }}");
  assert(classifier?.run);
  assert.equal(
    selector?.env?.CI_RELEASE_VERSION_ONLY,
    "${{ steps.release_version.outputs.version_only || 'false' }}",
  );
  const script = selector?.run;
  assert(script);
  const base = "b".repeat(40);
  const head = "a".repeat(40);
  const empty = {
    packages: "false",
    native_mode: "off",
    runtime: "false",
    runtime_mode: "off",
  };
  const baseline = { ...empty, native_mode: "fast" };
  const releasePr = {
    CI_PR_BASE: "main",
    CI_PR_HEAD: "release-please--branches--main",
    CI_PR_REPOSITORY: "oxface/gloaming",
    GITHUB_EVENT_NAME: "pull_request",
  };
  const cases: [NodeJS.ProcessEnv, typeof empty, string][] = [
    [{}, empty, "Changed paths and affected projects"],
    [
      { ...releasePr, CI_PACKAGES: "true", CI_RELEASE_VERSION_ONLY: "true" },
      {
        packages: "true",
        native_mode: "full",
        runtime: "true",
        runtime_mode: "full",
      },
      "Release PR: full validation",
    ],
    [
      releasePr,
      { ...empty, native_mode: "full", runtime: "true", runtime_mode: "full" },
      "Release PR: full validation",
    ],
    ...[
      { CI_PR_REPOSITORY: "contributor/gloaming" },
      { CI_PR_BASE: "maintenance" },
      { CI_PR_HEAD: "fix/another-change" },
      { GITHUB_EVENT_NAME: "push" },
    ].map((override): (typeof cases)[number] => [
      { ...releasePr, ...override },
      empty,
      "Changed paths and affected projects",
    ]),
    [
      { CI_SHARED: "true", CI_REPOSITORY_DOTNET: "true", CI_RUNTIME: "true" },
      {
        ...empty,
        native_mode: "affected",
        runtime: "true",
        runtime_mode: "smoke",
      },
      "Changed paths and affected projects",
    ],
    [
      { CI_BASE: "" },
      { ...baseline, packages: "true" },
      "No usable comparison base",
    ],
    [{ CI_SHARED: "true" }, baseline, "Shared or unmapped inputs"],
    [{ CI_UNMAPPED: "true" }, baseline, "Shared or unmapped inputs"],
    [
      {
        CI_REPOSITORY_DOTNET: "true",
        CI_PACKAGES: "true",
        CI_RELEASE_VERSION_ONLY: "true",
      },
      { ...baseline, packages: "true" },
      "Verified release version changes",
    ],
    [
      { CI_REPOSITORY_DOTNET: "true", CI_PACKAGES: "true" },
      {
        ...empty,
        packages: "true",
        native_mode: "affected",
      },
      "Changed paths and affected projects",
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
          CI_RUNTIME: "false",
          CI_RELEASE_VERSION_ONLY: "false",
          CI_PR_BASE: "",
          CI_PR_HEAD: "",
          CI_PR_REPOSITORY: "",
          GITHUB_EVENT_NAME: "pull_request",
          GITHUB_REPOSITORY: "oxface/gloaming",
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
        report.includes(`| Wholesale runtime | ${expected.runtime_mode} |`),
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

test("build, native tests and package smoke do not wait on runtime proofs", () => {
  for (const lane of ["checks", "pack", "runtime"])
    assert.equal(jobs[lane]?.needs, "changes", lane);
  assert.deepEqual(jobs.repository?.needs, [
    "changes",
    "checks",
    "pack",
    "runtime",
  ]);
  assert.equal(jobs.repository?.steps.length, 1);
  assert.deepEqual(Object.keys(events).sort(), ["pull_request", "push"]);
});

test("nightly and manual sweeps use only read-only validation jobs, not the required gate", () => {
  assert.deepEqual(extended.on, {
    schedule: [{ cron: "23 3 * * *" }],
    workflow_dispatch: {
      inputs: {
        performance: {
          description: "Performance suite to run",
          type: "choice",
          options: ["off", "all", "events", "messaging", "wholesale"],
          default: "off",
        },
      },
    },
  });
  assert.equal(extended.concurrency, undefined);
  assert.deepEqual(Object.keys(extended.jobs).sort(), ["checks", "runtime"]);
  for (const [id, file, workflow] of [
    ["checks", "repository-checks.yml", sharedChecks],
    ["runtime", "wholesale-runtime.yml", sharedRuntime],
  ] as const) {
    assert.deepEqual(Object.keys(workflow.on), ["workflow_call"]);
    assert.deepEqual(workflow.permissions, { contents: "read" });
    const invocation = extended.jobs[id]!;
    assert.equal(invocation.uses, `./.github/workflows/${file}`);
    assert.equal(jobs[id]?.uses, invocation.uses);
    assert(!Object.hasOwn(invocation, "secrets"));
    assert(!Object.hasOwn(jobs[id]!, "secrets"));
    assert(!invocation.name.includes("Repository integrity"));
    assert(
      Object.values(workflow.jobs).every(
        (job) => !job.name.includes("Repository integrity"),
      ),
    );
  }
  assert.deepEqual(extended.permissions, { contents: "read" });
  assert.deepEqual(extended.jobs.checks?.with, {
    native_mode: "full",
    release_tools: true,
  });
  assert.deepEqual(extended.jobs.runtime?.with, {
    mode: "full",
    performance:
      "${{ github.event_name == 'workflow_dispatch' && inputs.performance || 'off' }}",
  });
  assert.deepEqual(jobs.runtime?.with, {
    mode: "${{ needs.changes.outputs.runtime_mode }}",
  });
  assert.equal(
    jobs.changes?.outputs?.runtime_mode,
    "${{ steps.plan.outputs.runtime_mode }}",
  );
  assert.deepEqual(jobs.checks?.with, {
    base: "${{ needs.changes.outputs.base }}",
    native_mode: "${{ needs.changes.outputs.native_mode }}",
    release_tools:
      "${{ needs.changes.outputs.packages == 'true' || needs.changes.outputs.native_mode == 'full' }}",
  });
});

test("the merge gate validates each selected proof and the always-required checks", () => {
  assert.deepEqual(Object.keys(jobs).sort(), [
    "changes",
    "checks",
    "pack",
    "repository",
    "runtime",
  ]);
  for (const [job, name] of [
    ["pack", "packages"],
    ["runtime", "runtime"],
  ] as const) {
    assert.equal(jobs[job]?.if, `needs.changes.outputs.${name} == 'true'`);
    assert.equal(
      jobs.changes?.outputs?.[name],
      `\${{ steps.plan.outputs.${name} }}`,
    );
  }

  const repository = jobs.repository!;
  assert.equal(repository.steps[0]?.id, "gate");
  assert.deepEqual(repository.steps[0]?.env, {
    SCOPE_RESULT: "${{ needs.changes.result }}",
    CHECKS_RESULT: "${{ needs.checks.result }}",
    PACK_SELECTED: "${{ needs.changes.outputs.packages }}",
    PACK_RESULT: "${{ needs.pack.result }}",
    RUNTIME_SELECTED: "${{ needs.changes.outputs.runtime }}",
    RUNTIME_RESULT: "${{ needs.runtime.result }}",
  });
});

test("native execution dispatches only the selected suite and rejects unknown modes", () => {
  const script = sharedChecks.jobs.checks!.steps.find(
    ({ id }) => id === "native",
  )?.run;
  assert(script);
  for (const [mode, command] of [
    ["fast", "test:fast"],
    ["affected", "test:affected"],
    ["full", "test:ordinary"],
    ["off", ""],
    ["", ""],
  ] as const) {
    const result: SpawnSyncReturns<string> = spawnSync(
      "bash",
      ["-e", "-c", `npm() { printf '%s\\n' "$@"; };\n${script}`],
      {
        cwd: root,
        encoding: "utf8",
        env: { ...process.env, NATIVE_MODE: mode },
      },
    );
    assert.ifError(result.error);
    assert.equal(result.status, mode ? 0 : 1, result.stdout);
    if (command) assert.equal(result.stdout.split("\n")[1], command);
    else if (mode) assert.equal(result.stdout, "");
    else assert.match(result.stdout, /Unexpected native test selection/);
  }
});

test("Repository integrity fails on scope errors and unexpected proof statuses", () => {
  const script = jobs.repository!.steps[0]?.run;
  assert(script);
  const skipped = {
    SCOPE_RESULT: "success",
    CHECKS_RESULT: "success",
    PACK_SELECTED: "false",
    PACK_RESULT: "skipped",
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
  for (const result of ["failure", "cancelled", "skipped", ""])
    verify({ CHECKS_RESULT: result }, `Repository checks was ${result}`);

  for (const proof of ["PACK", "RUNTIME"]) {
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
