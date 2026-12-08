import assert from "node:assert/strict";
import { readdirSync, readFileSync } from "node:fs";
import { join, relative, resolve } from "node:path";
import { DOMParser, type Element } from "@xmldom/xmldom";

const root = resolve(
  process.env.GITHUB_WORKSPACE ?? resolve(import.meta.dirname, "../.."),
);
const trxNamespace = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
const runtimeProject = "samples/Wholesale/RuntimeComposition.Tests";

function readReport(path: string) {
  const xml = new DOMParser({
    onError: () => assert.fail("Malformed or unclosed TRX document"),
  }).parseFromString(readFileSync(path, "utf8"), "application/xml");
  assert(!xml.doctype, "Unexpected TRX doctype");
  const run = xml.documentElement;
  assert(
    run?.localName === "TestRun" && run.namespaceURI === trxNamespace,
    "Unexpected TRX root or namespace",
  );
  const attr = (element: Element, name: string) => {
    const value = element.getAttribute(name);
    assert(value, `Missing TRX attribute ${name}`);
    return value;
  };
  const children = (parent: Element, name: string) =>
    [...parent.children].filter(
      (child) =>
        child.localName === name && child.namespaceURI === trxNamespace,
    );
  const one = (parent: Element, name: string) => {
    const matched = children(parent, name);
    assert.equal(matched.length, 1, `Expected one TRX ${name}`);
    return matched[0]!;
  };
  const definitions = new Map<string, { project: string; method: string }>();
  for (const element of children(one(run, "TestDefinitions"), "UnitTest")) {
    const id = attr(element, "id");
    assert(!definitions.has(id), "Duplicate test definition");
    const method = one(element, "TestMethod");
    const code = attr(method, "codeBase");
    const marker = code.lastIndexOf("/bin/");
    assert(marker > 0 && code.endsWith(".dll"), "Unexpected test binary path");
    definitions.set(id, {
      project: relative(root, resolve(code.slice(0, marker))),
      method: `${attr(method, "className")}.${attr(method, "name")}`,
    });
  }
  const seen = new Set<string>();
  const cases = children(one(run, "Results"), "UnitTestResult").map(
    (element) => {
      const id = attr(element, "testId");
      assert(!seen.has(id), "Duplicate test result");
      seen.add(id);
      const entry = definitions.get(id);
      assert(entry, "Test result has no matching definition");
      return {
        ...entry,
        name: attr(element, "testName"),
        outcome: attr(element, "outcome"),
      };
    },
  );
  const summary = one(run, "ResultSummary");
  const counters = one(summary, "Counters");
  assert(cases.length > 0, "No test results");
  const projects = new Set(cases.map((entry) => entry.project));
  assert.equal(projects.size, 1, "A TRX report must identify one test project");
  const failed = cases.find(
    (entry) => !["Passed", "NotRunnable"].includes(entry.outcome),
  );
  assert(!failed, `Test result was ${failed?.outcome}`);
  const passed = cases.filter((entry) => entry.outcome === "Passed");
  assert.equal(
    attr(counters, "total"),
    String(cases.length),
    "TRX total counters do not match results",
  );
  assert.equal(
    attr(counters, "passed"),
    String(passed.length),
    "TRX passed counters do not match results",
  );
  assert.equal(
    attr(counters, "executed"),
    String(cases.filter((entry) => entry.outcome !== "NotRunnable").length),
    "TRX executed counters do not match results",
  );
  assert(passed.length > 0, "No passing test results");
  assert.equal(
    attr(summary, "outcome"),
    "Completed",
    "Test run did not complete",
  );
  return { project: cases[0]!.project, cases };
}

type TestGraph = {
  tasks: {
    tasks: Record<
      string,
      { projectRoot: string; target: { project: string; target: string } }
    >;
  };
};

function requireNative(directory: string, mode: string, graphPath: string) {
  assert(
    ["architecture", "fast", "affected", "full"].includes(mode),
    "Unknown native proof mode",
  );
  const graph = JSON.parse(readFileSync(graphPath, "utf8")) as TestGraph;
  assert(
    graph.tasks?.tasks &&
      Object.getPrototypeOf(graph.tasks.tasks) === Object.prototype,
    "Missing Nx task graph",
  );
  const tasks = Object.entries(graph.tasks.tasks);
  assert(
    tasks.length || mode === "affected",
    "Unexpected empty Nx test selection",
  );
  if (mode === "architecture")
    assert.deepEqual(
      tasks.map(([id]) => id),
      ["ArchitectureTests:test-dotnet"],
      "Unexpected architecture selection",
    );
  const expected = new Set<string>();
  for (const [id, task] of tasks) {
    assert(
      task.target.target === "test-dotnet" &&
        id === `${task.target.project}:test-dotnet` &&
        task.projectRoot,
      "Unexpected Nx test task",
    );
    assert(!expected.has(task.projectRoot), "Duplicate planned test project");
    expected.add(task.projectRoot);
  }
  const reported = new Set<string>();
  for (const name of readdirSync(directory).filter((file) =>
    file.endsWith(".trx"),
  )) {
    const { project, cases } = readReport(join(directory, name));
    assert(expected.has(project), `Unexpected native report for ${project}`);
    assert(!reported.has(project), `Duplicate native report for ${project}`);
    for (const entry of cases)
      assert.equal(
        entry.outcome,
        "Passed",
        `${project} result was ${entry.outcome}`,
      );
    reported.add(project);
  }
  const missing = [...expected].filter((project) => !reported.has(project));
  assert(!missing.length, `Missing native reports: ${missing.join(", ")}`);
  console.log(
    `Verified ${reported.size} native test project reports (${mode}).`,
  );
}

const wholesaleNamespace =
  "Gloaming.Samples.Wholesale.RuntimeComposition.Tests";
const setup =
  "RuntimeTests.ExplicitSetupEnablesRealCatalogAndDatabaseOutageLeavesApiAlive";
const cleanup =
  "ContainerCleanupRuntimeTests.PreservesTheSessionWhileEitherOwnerIsAlive";
const explicitPerformance = "BrowserTests.MeasuresAuthenticatedDraftOrderPages";

function requireWholesale(directory: string, mode: string) {
  assert(mode === "smoke" || mode === "full", "Unexpected Wholesale mode");
  function requireCases(suite: string, expected: string[]) {
    const { project, cases } = readReport(
      join(directory, `wholesale-${suite}.trx`),
    );
    assert.equal(
      project,
      runtimeProject,
      `Unexpected Wholesale ${suite} project`,
    );
    const executed = cases.flatMap(({ name, method, outcome }) => {
      if (
        suite === "browser" &&
        method === `${wholesaleNamespace}.${explicitPerformance}` &&
        outcome === "NotRunnable"
      )
        return [];
      assert.equal(
        outcome,
        "Passed",
        `Wholesale ${suite} result was ${outcome}`,
      );
      assert(
        name === method || name.startsWith(`${method}(`),
        `Unexpected Wholesale ${suite} case name`,
      );
      return [name];
    });
    assert.deepEqual(
      executed.sort(),
      expected.map((name) => `${wholesaleNamespace}.${name}`).sort(),
      `Unexpected Wholesale ${suite} cases`,
    );
  }
  if (mode === "full")
    requireCases("browser", [
      "BrowserTests.AlphaLogsInSelectsTwoTenantsAndCommitsProtectedProfileEditWithRowSecurity",
      "BrowserTests.RealUnmappedAccountIsRejectedWithoutEmailLinkingOrProvisioning",
    ]);
  requireCases(
    "system",
    mode === "smoke"
      ? [setup]
      : [
          setup,
          "RowSecurityRuntimeTests.ExplicitRlsSetupCreatesRestrictedRuntimeAndStartsApiWithoutOwnerCredentials",
          "ContainerCleanupRuntimeTests.SelectsOnlyAbandonedWholesaleSessionsAndTheirTunnel",
          `${cleanup}(live: 101)`,
          `${cleanup}(live: 102)`,
        ],
  );
  console.log(`Verified Wholesale ${mode} case reports.`);
}

try {
  const [kind, mode, directory, graphPath] = process.argv.slice(2);
  assert(mode && directory, "Expected a proof mode and report directory");
  if (kind === "native" && graphPath) requireNative(directory, mode, graphPath);
  else if (kind === "wholesale" && !graphPath)
    requireWholesale(directory, mode);
  else
    assert.fail(
      "Expected native <mode> <directory> <graph> or wholesale <mode> <directory>",
    );
} catch (error) {
  // Report parser diagnostics without echoing arbitrary test output or attachments.
  console.error(
    error instanceof Error ? error.message : "Unable to verify test reports",
  );
  process.exitCode = 1;
}
