import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import test from "node:test";

const root = resolve(import.meta.dirname, "../..");
const verifier = resolve(import.meta.dirname, "verify-test-reports.ts");
const environment = { ...process.env, GITHUB_WORKSPACE: root };
const namespace = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
function trx(
  project: string,
  outcome = "Passed",
  name = "Proof",
  count = 1,
  className = "Example.Tests",
) {
  const id = "case-1";
  const code = join(root, project, "bin/Debug/net10.0/Tests.dll");
  return `<TestRun xmlns="${namespace}">
  <Results><UnitTestResult testId="${id}" testName="${className}.${name}" outcome="${outcome}" /></Results>
  <TestDefinitions><UnitTest id="${id}"><TestMethod codeBase="${code}" className="${className}" name="${name}" /></UnitTest></TestDefinitions>
  <ResultSummary outcome="Completed"><Counters total="${count}" executed="${count}" passed="${count}" /></ResultSummary>
</TestRun>`;
}

void test("native reports must reconcile with every project in the selected graph", (context) => {
  const directory = mkdtempSync(join(tmpdir(), "native-proof-"));
  context.after(() => rmSync(directory, { recursive: true, force: true }));
  const graph = join(directory, "graph.json");
  const roots = ["src/proof/Alpha", "tests/Beta"];
  const plan = (projects: string[]) =>
    writeFileSync(
      graph,
      JSON.stringify({
        tasks: {
          tasks: Object.fromEntries(
            projects.map((projectRoot, index) => [
              `Proof${index}:test-dotnet`,
              {
                projectRoot,
                target: { target: "test-dotnet", project: `Proof${index}` },
              },
            ]),
          ),
        },
      }),
    );
  const run = (mode = "full") =>
    spawnSync(process.execPath, [verifier, "native", mode, directory, graph], {
      encoding: "utf8",
      env: environment,
    });
  const alpha = join(directory, "one.trx"),
    beta = join(directory, "two.trx");
  plan(roots);
  writeFileSync(alpha, trx(roots[0]!));
  assert.match(run().stderr, /Missing.*tests\/Beta/);
  for (const [contents, failure] of [
    [trx(roots[0]!), /Duplicate/],
    [trx("tests/Unselected"), /Unexpected/],
    [trx(roots[1]!, "Failed"), /Failed/],
    [trx(roots[1]!, "NotExecuted"), /NotExecuted/],
    [trx(roots[1]!, "Passed", "Proof", 0), /counters/],
    [trx(roots[1]!).replace(namespace, "urn:wrong"), /namespace/],
    [trx(roots[1]!).replace("</TestRun>", ""), /unclosed/i],
  ] as const) {
    writeFileSync(beta, contents);
    const result = run();
    assert.equal(result.status, 1, contents);
    assert.match(result.stderr, failure);
  }
  writeFileSync(beta, trx(roots[1]!));
  const pass = run();
  assert.equal(pass.status, 0, pass.stderr);
  for (const path of [alpha, beta]) rmSync(path);
  plan([]);
  assert.equal(run("affected").status, 0);
  assert.match(run("full").stderr, /empty/i);
  writeFileSync(graph, "{}");
  assert.equal(run("affected").status, 1);
});

void test("Wholesale smoke accepts only its system case and full requires the browser report", (context) => {
  const directory = mkdtempSync(join(tmpdir(), "wholesale-proof-"));
  context.after(() => rmSync(directory, { recursive: true, force: true }));
  const system = join(directory, "wholesale-system.trx");
  const run = (mode: string) =>
    spawnSync(process.execPath, [verifier, "wholesale", mode, directory], {
      encoding: "utf8",
      env: environment,
    });
  assert.match(run("smoke").stderr, /wholesale-system\.trx/);
  writeFileSync(system, trx("samples/Wholesale/RuntimeComposition.Tests"));
  assert.match(run("smoke").stderr, /Wholesale system cases/);
  writeFileSync(
    system,
    trx(
      "samples/Wholesale/RuntimeComposition.Tests",
      "Passed",
      "ExplicitSetupEnablesRealCatalogAndDatabaseOutageLeavesApiAlive",
      1,
      "Gloaming.Samples.Wholesale.RuntimeComposition.Tests.RuntimeTests",
    ),
  );
  const smoke = run("smoke");
  assert.equal(smoke.status, 0, smoke.stderr);
  assert.match(run("full").stderr, /wholesale-browser\.trx/);
  writeFileSync(
    join(directory, "wholesale-browser.trx"),
    trx("samples/Wholesale/RuntimeComposition.Tests"),
  );
  assert.match(run("full").stderr, /Wholesale browser cases/);
});
