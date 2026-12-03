import { execFileSync } from "node:child_process";
import { setTimeout } from "node:timers/promises";

const waiting = { state: "waiting" } as const;
type Result =
  | typeof waiting
  | { state: "passed"; runId: number }
  | { state: "blocked"; runId: number };

function records(response: unknown, key: string): Record<string, unknown>[] {
  const data = response as Record<string, unknown> | null;
  const list = data?.[key];
  if (
    !Array.isArray(list) ||
    list.length !== data?.total_count ||
    list.some((item) => !item || typeof item !== "object")
  ) {
    throw new Error(`Incomplete GitHub Actions ${key} response`);
  }
  return list as Record<string, unknown>[];
}

function identifier(value: unknown): number {
  if (typeof value !== "number" || !Number.isSafeInteger(value) || value < 1)
    throw new Error("Invalid GitHub Actions run or attempt identifier");
  return value;
}

export function checkReleaseIntegrity(
  repo: string,
  sha: string,
  api: (endpoint: string) => unknown,
): Result {
  if (!/^[0-9a-f]{40}$/.test(sha)) throw new Error("Invalid release commit");
  if (repo !== "oxface/gloaming") throw new Error("Invalid release repository");
  const actions = `repos/${repo}/actions`;
  const runs = records(
    api(
      `${actions}/workflows/ci.yml/runs?branch=main&event=push&head_sha=${sha}&per_page=100`,
    ),
    "workflow_runs",
  );
  const latest = runs
    .filter(
      (run) =>
        run.head_sha === sha &&
        run.head_branch === "main" &&
        run.event === "push",
    )
    .map((run) => ({ run, id: identifier(run.id) }))
    .sort((a, b) => b.id - a.id)[0];
  if (!latest || latest.run.status !== "completed") return waiting;

  const { id: runId, run } = latest;
  const blocked = { state: "blocked", runId } as const;
  if (run.conclusion !== "success") return blocked;
  const attempt = identifier(run.run_attempt);
  const jobs = records(
    api(`${actions}/runs/${runId}/attempts/${attempt}/jobs?per_page=100`),
    "jobs",
  );
  const gates = jobs.filter((job) => job.name === "Repository integrity");
  const gate = gates[0];
  return gates.length === 1 &&
    gate?.status === "completed" &&
    gate.conclusion === "success"
    ? { state: "passed", runId }
    : blocked;
}

if (import.meta.main) {
  const repo = process.env.GITHUB_REPOSITORY ?? "";
  const sha = process.env.GITHUB_SHA ?? "";
  const deadline = Date.now() + 35 * 60_000;
  const api = (endpoint: string): unknown =>
    JSON.parse(
      execFileSync("gh", ["api", endpoint], {
        encoding: "utf8",
        timeout: 30_000,
      }),
    );
  while (true) {
    const result = checkReleaseIntegrity(repo, sha, api);
    if (result.state !== "waiting") {
      const url = `https://github.com/${repo}/actions/runs/${result.runId}`;
      if (result.state === "blocked")
        throw new Error(`Required CI is not green for ${sha}: ${url}`);
      console.log(`Repository integrity passed for ${sha}: ${url}`);
      break;
    }
    if (Date.now() >= deadline)
      throw new Error(`Timed out waiting for CI on ${sha}`);
    console.log(`Waiting for main push CI on ${sha}`);
    await setTimeout(30_000);
  }
}
