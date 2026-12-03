import assert from "node:assert/strict";
import test from "node:test";
import { releaseNotes } from "./release-notes.ts";

const changelog = `# Changelog\n\n## [0.2.0](https://example.invalid/compare) (2026-12-03)\n\n### Features\n\n- exact candidate note\n\n## 0.1.0 (2026-11-28)\n\n- previous release\n`;

test("notes must come from the exact version section, not the latest heading", () => {
  assert.equal(
    releaseNotes(changelog, "0.2.0"),
    "### Features\n\n- exact candidate note",
  );
  assert.equal(releaseNotes(changelog, "0.1.0"), "- previous release");
});

test("missing or empty notes fail before announcement", () => {
  assert.throws(() => releaseNotes(changelog, "0.2.1"), /0\.2\.1/);
  assert.throws(
    () => releaseNotes("## 0.2.1\n\n## 0.2.0\n- old note", "0.2.1"),
    /0\.2\.1/,
  );
});
