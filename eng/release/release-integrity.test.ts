import assert from "node:assert/strict";
import test from "node:test";
import { checkReleaseIntegrity } from "./release-integrity.ts";

const repository = "oxface/gloaming";
const sha = "a".repeat(40);
const runsApi = `repos/${repository}/actions/workflows/ci.yml/runs?branch=main&event=push&head_sha=${sha}&per_page=100`;
const jobsApi = `repos/${repository}/actions/runs/42/attempts/2/jobs?per_page=100`;
const green = {
  id: 42,
  head_sha: sha,
  head_branch: "main",
  event: "push",
  status: "completed",
  conclusion: "success",
  run_attempt: 2,
};
const gate = {
  name: "Repository integrity",
  status: "completed",
  conclusion: "success",
};

const check = (runs: unknown[], jobs: unknown[] = [gate]) =>
  checkReleaseIntegrity(repository, sha, (endpoint) => {
    if (endpoint === runsApi)
      return { total_count: runs.length, workflow_runs: runs };
    assert.equal(endpoint, jobsApi);
    return { total_count: jobs.length, jobs };
  });

test("requires the exact main push and the real integrity job on the current attempt", () => {
  const otherRuns = [
    { ...green, head_sha: "b".repeat(40) },
    { ...green, event: "pull_request" },
    { ...green, event: "schedule" },
    { ...green, head_branch: "topic" },
  ];
  assert.equal(check(otherRuns).state, "waiting");
  assert.deepEqual(check([...otherRuns, green]), {
    state: "passed",
    runId: 42,
  });
  assert.equal(
    check([{ ...green, status: "queued", conclusion: null }]).state,
    "waiting",
  );
  assert.deepEqual(
    check([green, { ...green, id: 43, conclusion: "failure" }]),
    {
      state: "blocked",
      runId: 43,
    },
  );
  for (const conclusion of ["failure", "cancelled", "skipped", "neutral"])
    assert.equal(
      check([{ ...green, conclusion }]).state,
      "blocked",
      conclusion,
    );
  for (const jobs of [
    [],
    [{ ...gate, name: "Repository integrity (deferred)" }],
    [{ ...gate, conclusion: "skipped" }],
    [{ ...gate, conclusion: "failure" }],
    [gate, gate],
  ])
    assert.equal(check([green], jobs).state, "blocked");
});

test("an incomplete response or failed lookup cannot allow publication", () => {
  assert.throws(
    () =>
      checkReleaseIntegrity(repository, sha, () => {
        throw new Error("API unavailable");
      }),
    /API unavailable/,
  );
  assert.throws(
    () =>
      checkReleaseIntegrity(repository, sha, () => ({
        total_count: 2,
        workflow_runs: [green],
      })),
    /Incomplete/,
  );
  assert.throws(
    () =>
      checkReleaseIntegrity(repository, "main", () =>
        assert.fail("Unexpected call"),
      ),
    /Invalid release commit/,
  );
});
