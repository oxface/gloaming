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
  const system = job.steps.find((step) =>
    step.name.startsWith("Test runtime setup"),
  );
  const scripts = (
    JSON.parse(read("package.json")) as { scripts: Record<string, string> }
  ).scripts;
  for (const [mode, script] of [
    ["smoke", "test:system:smoke"],
    ["full", "test:system"],
  ] as const) {
    assert.match(
      system?.run ?? "",
      new RegExp(`${mode}\\) command=\\(npm run ${script} --\\)`),
    );
    assert(scripts[script], script);
  }
});

const filters = load(read(".github/ci-paths.yml")) as Record<string, string[]>;
type ValidationWorkflow = {
  name: string;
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

test("non-Markdown inputs outside mapped source roots select at least the fast baseline", () => {
  assert.deepEqual(Object.keys(filters).sort(), [
    "baseline",
    "packages",
    "release_version",
    "repository_dotnet",
    "runtime",
  ]);
  for (const path of [
    "nx.json",
    "package-lock.json",
    "Directory.Packages.props",
    ".github/workflows/ci.yml",
    ".config/dotnet-tools.json",
    "eng/repository/run-suites.ts",
    "future/build-input.json",
  ])
    assert(matches("baseline", path), path);
  // Build and project files inside the .NET roots select affected tests instead.
  for (const path of [
    "src/Directory.Build.props",
    "samples/Wholesale/Directory.Build.props",
    "tests/future/input.json",
    "eng/release/tests/KafkaProxy.Tests.csproj",
    "eng/release/Directory.Build.props",
  ])
    assert(matches("repository_dotnet", path), path);
  for (const path of ["README.md", "eng/repository/README.md", "src/README.md"])
    assert(!matches("baseline", path), path);
});

test("skill source has its packed consumer proof without forcing unrelated native suites", () => {
  for (const path of [
    "modular-monolith-patterns/src/cli.ts",
    "modular-monolith-patterns/eng/bundle.ts",
    "modular-monolith-patterns/package-lock.json",
  ]) {
    assert(!matches("baseline", path));
    assert(!matches("repository_dotnet", path));
  }
  const proof = sharedChecks.jobs.checks!.steps.find((step) =>
    step.run?.includes("npm --prefix modular-monolith-patterns run check"),
  );
  assert(
    proof,
    "Repository integrity must include the packed skill consumer proof.",
  );
  assert.equal(proof.if, undefined);
});

test("every repository check verifies C# formatting once from the root", () => {
  const steps = sharedChecks.jobs.checks!.steps as {
    if?: string;
    uses?: string;
    run?: string;
  }[];
  const formatting = steps.filter((step) => step.run?.includes("csharpier"));
  assert.deepEqual(
    formatting.map((step) => step.run),
    ["dotnet csharpier check . --include-generated"],
  );
  for (const step of [
    steps.find((step) => step.uses?.startsWith("actions/setup-dotnet@")),
    steps.find((step) => step.run === "dotnet tool restore"),
    formatting[0],
  ]) {
    assert(step);
    assert.equal(step.if, undefined);
  }
  const release = JSON.parse(read("eng/release/package.json")) as {
    scripts: Record<string, string>;
  };
  for (const script of Object.values(release.scripts))
    assert.doesNotMatch(script, /csharpier/);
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
  assert(!matches("baseline", proxyTest));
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
    package_proofs: "false",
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
    ...[
      { ...releasePr, CI_PACKAGES: "true", CI_RELEASE_VERSION_ONLY: "true" },
      releasePr,
    ].map((overrides): (typeof cases)[number] => [
      overrides,
      {
        packages: "true",
        package_proofs: "true",
        native_mode: "full",
        runtime: "true",
        runtime_mode: "full",
      },
      "Release PR: full validation and package proofs",
    ]),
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
      { CI_BASELINE: "true", CI_REPOSITORY_DOTNET: "true", CI_RUNTIME: "true" },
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
    [{ CI_BASELINE: "true" }, baseline, "Inputs outside mapped source roots"],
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
          CI_BASELINE: "false",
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

test("extended validation uses only read-only validation jobs, not the required gate", () => {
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
  assert.equal(extended.name, "Extended validation");
  for (const workflow of [extended, { jobs }])
    assert.deepEqual(
      [workflow.jobs.checks?.name, workflow.jobs.runtime?.name],
      ["Repository checks", "Wholesale validation"],
    );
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

  const proof = jobs.repository?.steps[0];
  for (const [workflow, job, output] of [
    [sharedChecks, "checks", "native_proof"],
    [sharedRuntime, "runtime", "runtime_proof"],
  ] as const) {
    const call = workflow.on.workflow_call as {
      outputs?: Record<string, { value: string }>;
    };
    assert.equal(
      call.outputs?.[output]?.value,
      `\${{ jobs.${job}.outputs.${output} }}`,
    );
    assert.equal(
      workflow.jobs[job]?.outputs?.[output],
      `\${{ steps.proof.outputs.${output} }}`,
    );
    const check = workflow.jobs[job]?.steps.find(({ id }) => id === "proof");
    assert.match(
      check?.run ?? "",
      /node eng\/repository\/verify-test-reports\.ts/,
    );
    assert(
      Object.values(proof?.env ?? {}).includes(
        `\${{ needs.${job}.outputs.${output} }}`,
      ),
    );
  }
  const repository = jobs.repository!;
  assert.equal(repository.steps[0]?.id, "gate");
  assert.deepEqual(repository.steps[0]?.env, {
    SCOPE_RESULT: "${{ needs.changes.result }}",
    CHECKS_RESULT: "${{ needs.checks.result }}",
    NATIVE_MODE: "${{ needs.changes.outputs.native_mode }}",
    NATIVE_PROOF: "${{ needs.checks.outputs.native_proof }}",
    PACK_SELECTED: "${{ needs.changes.outputs.packages }}",
    PACK_RESULT: "${{ needs.pack.result }}",
    PACKAGE_PROOFS_SELECTED: "${{ needs.changes.outputs.package_proofs }}",
    PACKAGE_PROOFS: "${{ needs.pack.outputs.package_proofs }}",
    RUNTIME_SELECTED: "${{ needs.changes.outputs.runtime }}",
    RUNTIME_RESULT: "${{ needs.runtime.result }}",
    RUNTIME_MODE: "${{ needs.changes.outputs.runtime_mode }}",
    RUNTIME_PROOF: "${{ needs.runtime.outputs.runtime_proof }}",
  });
});

test("native execution dispatches only the selected suite and rejects unknown modes", (context) => {
  const directory = mkdtempSync(resolve(tmpdir(), "gloaming-ci-native-"));
  context.after(() => rmSync(directory, { recursive: true, force: true }));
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
        env: { ...process.env, NATIVE_MODE: mode, RUNNER_TEMP: directory },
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
    NATIVE_MODE: "off",
    NATIVE_PROOF: "",
    PACKAGE_PROOFS_SELECTED: "false",
    PACKAGE_PROOFS: "",
    PACK_SELECTED: "false",
    PACK_RESULT: "skipped",
    RUNTIME_MODE: "off",
    RUNTIME_PROOF: "",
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
    verify({
      [selected]: "true",
      [status]: "success",
      ...(proof === "RUNTIME"
        ? { RUNTIME_MODE: "smoke", RUNTIME_PROOF: "smoke" }
        : {}),
    });
    for (const result of ["failure", "cancelled", "skipped"])
      verify(
        { [selected]: "true", [status]: result },
        `was ${result} (expected success)`,
      );
    verify({ [status]: "success" }, "was success (expected skipped)");
    verify({ [selected]: "" }, "Missing or invalid selection");
  }
  const release = {
    NATIVE_MODE: "full",
    NATIVE_PROOF: "full",
    PACKAGE_PROOFS_SELECTED: "true",
    PACKAGE_PROOFS: "verified",
    PACK_SELECTED: "true",
    PACK_RESULT: "success",
    RUNTIME_MODE: "full",
    RUNTIME_PROOF: "full",
    RUNTIME_SELECTED: "true",
    RUNTIME_RESULT: "success",
  };
  verify(release);
  verify(
    { PACKAGE_PROOFS_SELECTED: "true" },
    "Package consumer and Kafka proofs require packing",
  );
  for (const evidence of ["NATIVE_PROOF", "PACKAGE_PROOFS", "RUNTIME_PROOF"])
    for (const result of ["", "skipped", "failure", "cancelled"])
      verify(
        { ...release, [evidence]: result },
        "Missing or unexpected proof evidence",
      );
  verify(
    { ...release, RUNTIME_PROOF: "smoke" },
    "Missing or unexpected proof evidence",
  );
});
