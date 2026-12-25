import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { existsSync, readFileSync } from "node:fs";
import { basename, dirname, resolve } from "node:path";
import test from "node:test";
import { codeOf, misnamedAttributes, testMethods } from "./test-names.ts";

const root = resolve(import.meta.dirname, "../..");

// tests/README.md, "Test method names": {Subject}_{Scenario}_{ExpectedResult}, exactly three
// blocks separated by single underscores. A block is PascalCase: an ASCII capital, then ASCII
// letters and digits, so no block starts with a digit. Runs of capitals are accepted: an article
// before a word, as in "WhileAWriterIsOpen", is one.
const block = "[A-Z][A-Za-z0-9]*";
const testName = new RegExp(`^${block}_${block}_${block}$`);

// Tracked and new files, so that a test fails before it is committed.
const files = (pattern: string) =>
  execFileSync(
    "git",
    ["ls-files", "-z", "--cached", "--others", "--exclude-standard", pattern],
    { cwd: root, encoding: "utf8", maxBuffer: 16 * 1024 * 1024 },
  )
    .split("\0")
    .filter((file) => file !== "" && existsSync(resolve(root, file)));

test("every test method is named {Subject}_{Scenario}_{ExpectedResult}", () => {
  const projects = new Map(
    files("*.csproj").map((path) => [dirname(path), basename(path, ".csproj")]),
  );
  const project = (file: string) => {
    let directory = dirname(file);
    while (directory !== "." && !projects.has(directory))
      directory = dirname(directory);
    return projects.get(directory) ?? dirname(file);
  };

  let checked = 0;
  const problems = files("*.cs").flatMap((file) => {
    const code = codeOf(readFileSync(resolve(root, file), "utf8"));
    const methods = testMethods(code);
    checked += methods.length;
    return [
      ...methods.filter((method) => !testName.test(method.split(".")[1]!)),
      ...misnamedAttributes(code).map(
        (name) => `${name} (name it ...FactAttribute or ...TheoryAttribute)`,
      ),
    ].map((problem) => `${project(file)}: ${problem} in ${file}`);
  });

  assert(checked > 0);
  assert(
    problems.length === 0,
    `Test methods not named {Subject}_{Scenario}_{ExpectedResult} (tests/README.md, "Test method names"):\n${problems.sort().join("\n")}`,
  );
});

// Spellings of a test, and brackets and literals that are not one.
test("the test method name check reads every spelling of a test", () => {
  const code = codeOf(String.raw`
#region Cases
[Fact] void Top() {}
class A {
  [InlineData(new[] { 1 }), Theory] public void AfterAnArray() {}
  [InlineData(typeof(int[])), Theory] public void AfterAnArrayType() {}
  [method: Fact] public void WithATarget() {}
  [global::Xunit.Fact] public void WithAGlobalName() {}
  [X.Fact] public void WithAnAlias() {}
  [Trait("a", "]"), LinuxFact] public void ÄBad_OnX_IsY() {}
  #pragma warning disable
  [Fact]
  // [Theory]
  [Trait("Fact", "{")]
  public async Task Generic<T>() { int[] x = [Fact, Theory]; }
  [Fact(Skip = "x")] public void WithArguments() {}
  [RetryFact<int>] public void WithATypeArgument() {}
  [FactAttribute] public void WithTheFullName() {}
  /* why */ [Fact] public void AfterABlockComment() {}
  char a = '"'; [Fact] public void BetweenCharacters() {} char b = '"';
  string c = """ " { [Fact] void InARawString() {} " """;
  string d = @"\" + "{ [Fact] void AfterAVerbatimString() {}";
}
class Outer {
  class Inner { [Fact] public void InANestedClass() {} }
  [Fact] public void AfterANestedClass() {}
}
record B { [Fact] public void InARecord() {} }
record struct C { [Fact] public void InAStruct() {} }
sealed class RetryTest : FactAttribute;
class Retry(int times) : global::Xunit.TheoryAttribute {}
sealed class RetryFactAttribute : FactAttribute;
`);
  assert.deepEqual(testMethods(code), [
    "?.Top",
    "A.AfterAnArray",
    "A.AfterAnArrayType",
    "A.WithATarget",
    "A.WithAGlobalName",
    "A.WithAnAlias",
    "A.ÄBad_OnX_IsY",
    "A.Generic",
    "A.WithArguments",
    "A.WithATypeArgument",
    "A.WithTheFullName",
    "A.AfterABlockComment",
    "A.BetweenCharacters",
    "Inner.InANestedClass",
    "Outer.AfterANestedClass",
    "B.InARecord",
    "C.InAStruct",
  ]);
  assert(!testName.test("ÄBad_OnX_IsY"));
  assert.deepEqual(misnamedAttributes(code), ["RetryTest", "Retry"]);
});
