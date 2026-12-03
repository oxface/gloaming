import { execFileSync } from "node:child_process";
import { appendFileSync, readFileSync } from "node:fs";
import { releaseNotes } from "./release-notes.ts";

const manifest = ".release-please-manifest.json";
const componentPaths = [".", "modular-monolith-patterns"] as const;
const versionPattern = /^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$/;

type PullRequest = {
  number: number;
  merged_at: string | null;
  merge_commit_sha: string | null;
  base: { ref: string };
  head: { ref: string; repo: { full_name: string } | null };
  labels: { name: string }[];
};

function versions(value: unknown): string[] {
  if (
    !value ||
    typeof value !== "object" ||
    Object.keys(value).length !== componentPaths.length
  ) {
    throw new Error("Unexpected release manifest components");
  }
  return componentPaths.map((key) => {
    const version = (value as Record<string, unknown>)[key];
    if (typeof version !== "string" || !versionPattern.test(version)) {
      throw new Error(`Expected a stable release manifest version for ${key}`);
    }
    return version;
  });
}

function compare(a: string, b: string): number {
  const left = a.split(".").map(BigInt);
  const right = b.split(".").map(BigInt);
  for (const [index, value] of left.entries()) {
    const other = right[index]!;
    if (value !== other) return value > other ? 1 : -1;
  }
  return 0;
}

export function selectCandidate(
  sha: string,
  before: unknown,
  after: unknown,
  associated: PullRequest[],
) {
  if (!/^[0-9a-f]{40}$/.test(sha)) throw new Error("Invalid source SHA");
  const previous = versions(before);
  const current = versions(after);
  const changes = current.map((version, index) =>
    compare(version, previous[index]!),
  );
  if (changes.every((change) => change <= 0)) return undefined;
  if (changes.some((change) => change < 0))
    throw new Error("Cannot release a mixed version bump and rollback");

  const releases = associated.filter(
    (pr) =>
      pr.merge_commit_sha === sha &&
      pr.merged_at &&
      pr.base.ref === "main" &&
      pr.head.ref === "release-please--branches--main" &&
      pr.head.repo?.full_name === "oxface/gloaming" &&
      pr.labels.some(({ name }) => name === "autorelease: pending"),
  );
  const pr = releases[0];
  if (
    releases.length !== 1 ||
    !pr ||
    !Number.isSafeInteger(pr.number) ||
    pr.number <= 0
  ) {
    throw new Error(
      "Expected the exact merge of one pending Release Please PR",
    );
  }
  return {
    number: pr.number,
    nuget: changes[0] ? current[0]! : "",
    npm: changes[1] ? current[1]! : "",
  };
}

if (import.meta.main) {
  const { GITHUB_SHA: sha, GITHUB_OUTPUT: output } = process.env;
  if (!sha || !output || !/^[0-9a-f]{40}$/.test(sha))
    throw new Error("Missing release workflow context");
  const show = (rev: string, file: string) =>
    execFileSync("git", ["show", `${rev}:${file}`], { encoding: "utf8" });
  const candidate = selectCandidate(
    sha,
    JSON.parse(show(`${sha}^1`, manifest)) as unknown,
    JSON.parse(show(sha, manifest)) as unknown,
    JSON.parse(readFileSync(0, "utf8")) as PullRequest[],
  );
  if (candidate) {
    const notes = (file: string, version: string) => {
      if (!version) return "";
      const content = Buffer.from(releaseNotes(show(sha, file), version));
      // Keep the encoded value within the per-variable environment limit on Linux.
      if (content.length > 64 * 1024)
        throw new Error(`Release notes are too long for ${file}`);
      return content.toString("base64");
    };
    appendFileSync(
      output,
      `number=${candidate.number}\nnuget=${candidate.nuget}\nnpm=${candidate.npm}\n` +
        `nuget_notes=${notes("CHANGELOG.md", candidate.nuget)}\n` +
        `npm_notes=${notes("modular-monolith-patterns/CHANGELOG.md", candidate.npm)}\n`,
    );
    console.log(
      `PR #${candidate.number} at ${sha}: NuGet ${candidate.nuget || "unchanged"}; npm ${candidate.npm || "unchanged"}`,
    );
  }
}
