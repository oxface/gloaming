import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import test from "node:test";
import { exampleProblems } from "./readme-example.ts";

const root = resolve(import.meta.dirname, "../..");
const readme = "README.md";
const program = "src/Gloaming.Messaging/samples/FirstOutbox/Program.cs";
const region = "README example";

// The build compiles the program, so an example that equals its region compiles too.
test("the example in the root README is the region of the FirstOutbox sample", () => {
  const problems = exampleProblems(
    readFileSync(resolve(root, readme), "utf8"),
    readFileSync(resolve(root, program), "utf8"),
    region,
  );
  assert(
    problems.length === 0,
    `The one C# block of ${readme} must equal the region "${region}" of ${program}. Edit both files:\n${problems.join("\n")}`,
  );
});

test("the README example check sees a changed line and a missing or second block or region", () => {
  const block = (language: string, ...lines: string[]) =>
    ["```" + language, ...lines, "```", ""].join("\n");
  const source = (...lines: string[]) =>
    ["Before();", "#region Example", ...lines, "#endregion", ""].join("\n");
  const problems = (markdown: string, code: string) =>
    exampleProblems(markdown, code, "Example");
  const one = source("A();", "  B();");

  for (const language of ["csharp", "cs", "c#", "C#"])
    assert.deepEqual(
      problems(
        `Text\n\n${block(language, "A();", "  B();")}${block("sh", "ls")}`,
        one,
      ),
      [],
    );

  assert.deepEqual(problems(block("csharp", "A();", "B();"), one), [
    "README line 3: B();",
    "program line 4:   B();",
  ]);
  assert.deepEqual(problems(block("csharp", "A();"), one), [
    "README line 3: (the block has ended)",
    "program line 4:   B();",
  ]);
  assert.deepEqual(problems(block("csharp", "A();", "  B();", "C();"), one), [
    "README line 4: C();",
    "program line 5: (the region has ended)",
  ]);

  assert.deepEqual(problems(block("sh", "A();"), one), [
    "the README has 0 C# blocks, not one",
  ]);
  for (const language of ["csharp", "cs", "c#"])
    assert.deepEqual(
      problems(
        block("csharp", "A();", "  B();") + block(language, "C();"),
        one,
      ),
      ["the README has 2 C# blocks, not one"],
    );

  assert.deepEqual(problems(block("csharp", "A();"), "A();\n"), [
    'the program has 0 regions named "Example", not one',
  ]);
  assert.deepEqual(problems(block("csharp", "A();"), one + one), [
    'the program has 2 regions named "Example", not one',
  ]);
});
