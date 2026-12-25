// Reads the tests that xunit runs out of C# source text, for the test method name check
// (test-names.test.ts).

// The characters of a C# identifier.
const identifier = String.raw`[\p{L}\p{M}\p{N}\p{Pc}\p{Cf}]+`;

// The source without comments, preprocessor lines, strings and characters, whose brackets and
// words are not code.
export const codeOf = (source: string) =>
  source.replaceAll(
    /\/\/.*|\/\*[\s\S]*?\*\/|^[ \t]*#.*|("{3,})[\s\S]*?\1|(?:\$@|@\$?)"(?:""|[^"])*"|"(?:\\.|[^"\\\n])*"|'(?:\\.|[^'\\\n])+'/gm,
    (match) => (/^\s*[/#]/.test(match) ? " " : '""'),
  );

// The index after the attribute list that opens at `start`.
const afterList = (code: string, start: number) => {
  let depth = 0;
  for (let index = start; index < code.length; index++) {
    if (code[index] === "[") depth++;
    else if (code[index] === "]" && --depth === 0) return index + 1;
  }
  return code.length;
};

// Whether an attribute of the list at `start` ends in Fact or Theory, whatever stands before the
// name, such as "method:" or "global::Xunit.". Arguments and type arguments are dropped first.
const namesTest = (code: string, start: number) => {
  let list = code.slice(start + 1, afterList(code, start) - 1);
  for (let before = ""; before !== list;) {
    before = list;
    list = list.replace(/\([^()]*\)|<[^<>()]*>/g, "");
  }
  return list
    .split(",")
    .some((item) => /(?:Fact|Theory)(?:Attribute)?\s*$/.test(item));
};

// The innermost class, record or struct that is still open at `end`.
const enclosingType = (code: string, end: number) =>
  [
    ...code
      .slice(0, end)
      .matchAll(/\b(?:class|record|struct)\s+(\p{Lu}[\p{L}\p{N}_]*)/gu),
  ].findLast(({ index }) => {
    const body = code.slice(index, end);
    return body.split("{").length > body.split("}").length;
  })?.[1];

// Every method that xunit runs in the code of a file, as Type.Method. A test that is seen but whose
// name cannot be read is listed as unreadable, which fails. Known limits, where a test is not seen:
// - its attribute is renamed by a "using" alias;
// - its attribute comes from a package and derives from FactAttribute under another name;
// - a comment marker or an apostrophe in a string that an interpolated string nests, such as
//   $"{s.Replace("/*", "")}", hides it;
// - it is the method of an "#else" branch, under an attribute written before the "#if".
// None occurred when the check was added: review found the same 1824 test methods compiled.
export const testMethods = (code: string) => {
  const methods = new Map<number, string>();
  // A list opens a file or follows "{", "}", ";" or a list; other brackets are not attributes.
  for (const { index } of code.matchAll(/(?<=(?:^|[{};\]])\s*)\[/g)) {
    if (!namesTest(code, index)) continue;
    let end = afterList(code, index);
    while (/^\s*\[/.test(code.slice(end)))
      end = afterList(code, code.indexOf("[", end));

    const header = new RegExp(
      String.raw`^[^()[\]{};=]*?(${identifier})\s*(?:<[^()]*>)?\(`,
      "u",
    ).exec(code.slice(end));
    methods.set(
      end,
      `${enclosingType(code, index) ?? "?"}.${header?.[1] ?? "(unreadable declaration)"}`,
    );
  }
  return [...methods.values()];
};

// Attribute classes that xunit would run and that the check would not see by their name.
export const misnamedAttributes = (code: string) =>
  [
    ...code.matchAll(
      new RegExp(
        String.raw`\bclass\s+(${identifier})[^{};:]*:[^{};]*(?:Fact|Theory)Attribute\b`,
        "gu",
      ),
    ),
  ]
    .map((match) => match[1]!)
    .filter((name) => !/(?:Fact|Theory)Attribute$/.test(name));
