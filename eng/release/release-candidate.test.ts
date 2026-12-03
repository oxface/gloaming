import assert from "node:assert/strict";
import test from "node:test";
import { selectCandidate } from "./release-candidate.ts";

const sha = "a".repeat(40);
const pull = {
  number: 126,
  merged_at: "2026-12-03T10:00:00Z",
  merge_commit_sha: sha,
  base: { ref: "main" },
  head: {
    ref: "release-please--branches--main",
    repo: { full_name: "oxface/gloaming" },
  },
  labels: [{ name: "autorelease: pending" }],
};
const before = { ".": "0.1.2", "modular-monolith-patterns": "0.1.2" };
const after = { ...before, ".": "0.1.3" };

test("a release PR chooses only changed versions from the exact merge", () => {
  assert.deepEqual(selectCandidate(sha, before, after, [pull]), {
    number: 126,
    nuget: "0.1.3",
    npm: "",
  });
});

test("a newer head or an unrelated PR cannot qualify a version bump", () => {
  assert.throws(
    () => selectCandidate("b".repeat(40), before, after, [pull]),
    /exact merge/,
  );
  assert.throws(
    () =>
      selectCandidate(sha, before, after, [
        { ...pull, head: { ...pull.head, ref: "fix/version" } },
      ]),
    /exact merge/,
  );
});

test("an unchanged manifest or a version rollback needs no release", () => {
  assert.equal(selectCandidate(sha, before, before, []), undefined);
  assert.equal(selectCandidate(sha, after, before, []), undefined);
});

test("a grouped release qualifies both components, not arbitrary manifest keys", () => {
  assert.deepEqual(
    selectCandidate(
      sha,
      before,
      { ...after, "modular-monolith-patterns": "0.2.0" },
      [pull],
    ),
    { number: 126, nuget: "0.1.3", npm: "0.2.0" },
  );
  assert.throws(
    () => selectCandidate(sha, before, { ...after, unknown: "1.0.0" }, [pull]),
    /manifest/,
  );
});
