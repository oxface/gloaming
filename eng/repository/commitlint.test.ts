import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { join, resolve } from "node:path";
import test from "node:test";
import { pathToFileURL } from "node:url";

const root = resolve(import.meta.dirname, "../..");
const commitlint = join(
  import.meta.dirname,
  "node_modules/@commitlint/cli/cli.js",
);

// Runs commitlint with the root configuration, as the commit-msg hook does.
const lint = (message: string) =>
  spawnSync(process.execPath, [commitlint], {
    cwd: root,
    input: message,
    encoding: "utf8",
  });

const header = "fix(json)!: refuse a number";
const trailer = "Co-Authored-By: A <a@example.com>";

test("commitlint accepts a breaking note that prints whole on one line", () => {
  const notes = [
    "BREAKING CHANGE: write large numbers as strings",
    `BREAKING CHANGE: write large numbers as strings, or\nraise the limit\n\n${trailer}`,
    `BREAKING-CHANGE: write large numbers as strings\nRefs #1\n\n${trailer}`,
    "BREAKING CHANGE: catch the error with SQLSTATE\n42704. The other codes stay",
    "BREAKING CHANGE: raise the limit, then\n2) build",
    "BREAKING CHANGE: read it as a\n+ b",
    "BREAKING CHANGE: change these calls\n1. the first\n## the second",
    "BREAKING CHANGE: write strings\n\nCo-Authored-By: A\n <a@example.com>",
    "BREAKING CHANGE: write strings\n\n(cherry picked from commit 0123abc)",
    "BREAKING CHANGE: write strings, or\r\nraise the limit\r\n",
  ];
  const messages = [
    "fix(json): refuse a number\n\nOne paragraph.\n\n- and a list in the body",
    header,
    ...notes.map((note) => `${header}\n\n${note}`),
  ];
  for (const message of messages) {
    const { status, stdout } = lint(message);
    assert.equal(status, 0, `${message}\n${stdout}`);
  }
});

test("commitlint refuses a breaking note that would not print whole on one line", () => {
  const notes = [
    "BREAKING CHANGE: write large numbers as strings\n\nA second paragraph.",
    "BREAKING-CHANGE: write large numbers as strings\n\nA second paragraph.",
    "BREAKING CHANGE:write large numbers as strings\n\nA second paragraph.",
    "BREAKING CHANGE: write large numbers as strings\r\n\r\nA second paragraph.",
    "BREAKING CHANGE: change these calls\n- the first",
    "BREAKING CHANGE: write strings\n- or raise the limit",
    "BREAKING CHANGE:\n* the first\n* the second",
    "BREAKING CHANGE: change these calls\n#### Removed",
    "BREAKING CHANGE: change these calls\n  and these",
    "BREAKING CHANGE:\nwrite large numbers as strings",
    "BREAKING CHANGE: write large numbers as strings\nBREAKING CHANGE: or raise the limit",
  ];
  for (const note of notes) {
    const { status, stdout } = lint(`${header}\n\n${note}\n\n${trailer}`);
    assert.notEqual(status, 0, note);
    assert.match(stdout, /\[breaking-note-one-paragraph\]/, note);
  }
});

// The action in CI parses with commitlint 19, which leaves in a note the trailers that follow it and
// starts one at any line that begins with the words, with or without a colon. The CLI here does
// neither, so these cases give the rule the notes that version finds.
test("the breaking note rule discounts what the older parser adds to a note", async () => {
  const url = pathToFileURL(join(root, "commitlint.config.mjs")).href;
  const { default: config } = await import(url);
  const rule = config.plugins[0].rules["breaking-note-one-paragraph"];
  const passes = (body: string, ...texts: string[]) =>
    rule({
      raw: `${header}\n\n${body}`,
      notes: texts.map((text) => ({ title: "BREAKING CHANGE", text })),
    })[0];

  const signed = `write strings\n\n${trailer}\nSigned-off-by: B <b@example.com>`;
  assert.equal(passes(`BREAKING CHANGE: ${signed}`, signed), true);
  const two = `one\n\ntwo\n\n${trailer}`;
  assert.equal(passes(`BREAKING CHANGE: ${two}`, two), false);
  const folded = "write strings\n\nCo-Authored-By: A\n <a@example.com>";
  assert.equal(passes(`BREAKING CHANGE: ${folded}`, folded), true);

  const prose = "footer is written.\n\nMore prose.";
  const body = `The page says how a\nBREAKING CHANGE ${prose}`;
  assert.equal(passes(body, prose), true);
  assert.equal(
    passes(`${body}\n\nBREAKING CHANGE: write strings`, prose, "write strings"),
    true,
  );
  const example = "x\n\nMore prose.";
  assert.equal(
    passes(`An example:\n\n    BREAKING CHANGE: ${example}`, example),
    true,
  );
});
