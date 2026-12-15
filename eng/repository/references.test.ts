import assert from "node:assert/strict";
import { execFileSync, spawnSync } from "node:child_process";
import {
  chmodSync,
  mkdirSync,
  mkdtempSync,
  rmSync,
  symlinkSync,
  unlinkSync,
  writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { test } from "node:test";
import { checkRepository } from "./references.ts";

function writeFiles(root: string, files: Record<string, string>) {
  for (const [path, contents] of Object.entries(files)) {
    mkdirSync(dirname(join(root, path)), { recursive: true });
    writeFileSync(join(root, path), contents);
  }
}

function repository(
  files: Record<string, string>,
  run: (root: string) => void,
) {
  const root = mkdtempSync(join(tmpdir(), "gloaming-references-"));
  try {
    execFileSync("git", ["init", "--quiet", "--template="], { cwd: root });
    execFileSync(
      "git",
      ["config", "core.hooksPath", join(root, ".git/no-hooks")],
      { cwd: root },
    );
    writeFiles(root, files);
    run(root);
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
}

// A directory beside the repository, standing in for files outside the checkout.
function outsideDirectory(
  files: Record<string, string>,
  run: (outside: string) => void,
) {
  const outside = mkdtempSync(join(tmpdir(), "gloaming-references-outside-"));
  try {
    writeFiles(outside, files);
    run(outside);
  } finally {
    rmSync(outside, { recursive: true, force: true });
  }
}

const unreadSource = "source is not a regular file inside the repository";

// node:test's `timeout` cannot stop a synchronous scan, so a linear-time case runs the check
// in a child process that is stopped after this budget. Each case takes milliseconds; the
// quadratic and exponential scans these cases replaced took seconds to minutes.
const linearTimeBudget = 10_000;

function checkWithinBudget(root: string): ReturnType<typeof checkRepository> {
  const run = spawnSync(
    process.execPath,
    [
      "--input-type=module",
      "--eval",
      `import { checkRepository } from ${JSON.stringify(import.meta.resolve("./references.ts"))};
process.stdout.write(JSON.stringify(checkRepository(process.argv[1])));`,
      root,
    ],
    { encoding: "utf8", maxBuffer: 64 << 20, timeout: linearTimeBudget },
  );
  assert.ifError(run.error);
  assert.equal(run.status, 0, run.stderr);
  return JSON.parse(run.stdout);
}

test("checks inline links, images and reference definitions with encoded or escaped paths", () => {
  repository(
    {
      "docs/guide.md": [
        "[setup](../src/README.md#setup)",
        '![diagram](<images/a picture.svg> "title")',
        "[Unicode](caf%C3%A9.md?view=1#intro)",
        "[nested](nested(a(b)).md)",
        "[escaped](escaped\\(name\\).md)",
        "[read the details][details]",
        '[details]: ../src/README.md "details"',
        "[section](#missing-anchor) [web](https://example.invalid) [mail](mailto:a@example.invalid)",
      ].join("\n"),
      "src/README.md": "# Setup",
      "docs/images/a picture.svg": "<svg/>",
      "docs/café.md": "",
      "docs/nested(a(b)).md": "",
      "docs/escaped(name).md": "",
    },
    (root) => {
      const result = checkRepository(root);
      assert.deepEqual(result.issues, []);
      assert.equal(result.markdownTargets, 6);
    },
  );
});

test("ignores fenced examples, inline code and comments while preserving failure line numbers", () => {
  repository(
    {
      "README.md": [
        "~~~md",
        "[example](missing.md)",
        "```",
        "~~~",
        "````md",
        "[example](missing.md)",
        "```",
        "````",
        "`[example](missing.md)` <!-- [comment](missing.md) -->",
        "[live](missing.md)",
      ].join("\n"),
    },
    (root) => {
      assert.deepEqual(checkRepository(root).issues, [
        {
          file: "README.md",
          line: 10,
          target: "missing.md",
          reason: "target does not exist",
        },
      ]);
    },
  );
});

function brokenTargets(markdown: string) {
  let issues: { line: number; target: string; reason: string }[] = [];
  repository({ "README.md": markdown, "ok.md": "" }, (root) => {
    issues = checkRepository(root).issues.map((issue) => {
      assert.ok("line" in issue, issue.reason);
      return { line: issue.line, target: issue.target, reason: issue.reason };
    });
  });
  return issues;
}

const missing = (line: number) => ({
  line,
  target: "missing.md",
  reason: "target does not exist",
});

test("opens a backtick fence only when its info string has no backtick", () => {
  assert.deepEqual(
    brokenTargets(["```js``` text", "[x](missing.md)"].join("\n")),
    [missing(2)],
  );
  assert.deepEqual(
    brokenTargets(
      ["```md", "[x](missing.md)", "```", "[ok](ok.md)"].join("\n"),
    ),
    [],
  );
});

test("checks a reference definition whose destination follows a line ending", () => {
  assert.deepEqual(brokenTargets("[d]:\n  missing.md"), [missing(1)]);
  assert.deepEqual(brokenTargets("[d]: ok.md\n[e]:\n\tok.md"), []);
  assert.deepEqual(brokenTargets("[d]:\n\ntext"), [
    { line: 1, target: "", reason: "reference definition has no destination" },
  ]);
});

test("pairs inline code only between backtick runs of equal length", () => {
  assert.deepEqual(brokenTargets("``` [x](missing.md) ``"), [missing(1)]);
  assert.deepEqual(brokenTargets("text ``` [x](missing.md) ``"), [missing(1)]);
  assert.deepEqual(brokenTargets("text ``` `[x](missing.md)` ``"), []);
  assert.deepEqual(brokenTargets("`` a ` b `` [x](missing.md)"), [missing(1)]);
  assert.deepEqual(brokenTargets("`` a ` [x](missing.md) ``"), []);
});

test("does not open inline code with a backslash-escaped backtick", () => {
  assert.deepEqual(brokenTargets("\\`[x](missing.md)`"), [missing(1)]);
  assert.deepEqual(brokenTargets("\\``[x](missing.md)`"), []);
  assert.deepEqual(brokenTargets("\\\\`[x](missing.md)`"), []);
  assert.deepEqual(brokenTargets("`a\\` [x](missing.md) `b`"), [missing(1)]);
});

test("treats a fence marker inside a block-level HTML comment as comment text", () => {
  assert.deepEqual(
    brokenTargets(
      ["<!--", "```", "-->", "[x](missing.md)", "`[y](missing.md)`"].join("\n"),
    ),
    [missing(4)],
  );
  assert.deepEqual(
    brokenTargets(["<!-- a -->", "```", "[x](missing.md)", "```"].join("\n")),
    [],
  );
  for (const empty of ["<!-->", "<!--->"]) {
    assert.deepEqual(
      brokenTargets([empty, "```", "-->", "```", "[x](missing.md)"].join("\n")),
      [missing(5)],
    );
    assert.deepEqual(
      brokenTargets([`a ${empty} [x](missing.md)`, "-->"].join("\n")),
      [missing(1)],
    );
  }
});

test("closes a fence only when spaces or tabs follow its closing marker", () => {
  // CommonMark keeps the fence open, so the next marker closes it and the link is live.
  for (const space of ["\u00a0", "\f", "\v", "\u3000"]) {
    assert.deepEqual(
      brokenTargets(
        ["```", `\`\`\`${space}`, "```", "[x](missing.md)"].join("\n"),
      ),
      [missing(4)],
    );
  }
  assert.deepEqual(
    brokenTargets(["```", "``` \t", "[x](missing.md)"].join("\n")),
    [missing(3)],
  );
});

test("ends Markdown lines at CR and CRLF as well as LF", () => {
  // A closing fence ends at any CommonMark line ending, so the later link is live.
  assert.deepEqual(
    brokenTargets(
      ["```", "[x](missing.md)", "```\r", "[y](missing.md)"].join("\n"),
    ),
    [missing(4)],
  );
  assert.deepEqual(
    brokenTargets("```\n[x](missing.md)\r```\n[y](missing.md)"),
    [missing(4)],
  );
  assert.deepEqual(
    brokenTargets(
      ["```", "[x](missing.md)", "```", "[y](missing.md)"].join("\r\n"),
    ),
    [missing(4)],
  );
});

test("opens a fence whose info string contains a Unicode line or paragraph separator", () => {
  // CommonMark ends lines only at LF, CR and CRLF, so these belong to the info string.
  for (const separator of ["\u2028", "\u2029"]) {
    for (const fence of ["```", "~~~"]) {
      assert.deepEqual(
        brokenTargets(
          [
            `${fence}${separator}js`,
            "[x](missing.md)",
            fence,
            "[y](missing.md)",
            fence,
          ].join("\n"),
        ),
        [missing(4)],
      );
    }
    // Text after a closing marker keeps the fence open.
    assert.deepEqual(
      brokenTargets(
        [
          "```",
          `\`\`\`${separator}`,
          "[x](missing.md)",
          "```",
          "[y](missing.md)",
        ].join("\n"),
      ),
      [missing(5)],
    );
  }
});

test("treats a backslash in a destination as an escape only before ASCII punctuation", () => {
  // GitHub renders each destination below as `ok.md%5C`: a backslash before a space or tab
  // is literal, so the space or tab ends the destination. Reading past it checked a file
  // named after the whole text instead.
  const files = ['ok.md\\ "t"', 'ok.md\\\t"t"'];
  repository(
    {
      "README.md": [
        '[x](ok.md\\ "t")',
        "",
        '[d]: ok.md\\ "t"',
        "",
        '[y](ok.md\\\t"t")',
      ].join("\n"),
      ...Object.fromEntries(files.map((file) => [file, ""])),
    },
    (root) => {
      const broken = (line: number) => ({
        file: "README.md",
        line,
        target: "ok.md\\",
        reason: "target does not exist",
      });
      assert.deepEqual(checkRepository(root).issues, [
        broken(1),
        broken(3),
        broken(5),
      ]);
    },
  );
});

test("removes backslash escapes before percent-decoding a destination", () => {
  // GitHub renders the first four destinations with `%5C` kept, so each links to a path
  // with a literal backslash, which does not exist. Decoding `%5C` before removing
  // escapes made it escape the next character and checked `guide.md` instead. GitHub
  // renders line 9 as a link to `guide.md#setup`: an escaped `#` still starts a fragment.
  repository(
    {
      "docs/README.md": [
        "[x](guide%5C.md)",
        "[y](docs%5C/guide.md)",
        "[z](<guide%5C.md>)",
        "",
        "[d]: guide%5C.md",
        "",
        "[e](guide\\\\.md)",
        "",
        "[f](guide.md\\#setup)",
      ].join("\n"),
      "docs/guide.md": "",
      "docs/docs/guide.md": "",
    },
    (root) => {
      const broken = (line: number, target: string) => ({
        file: "docs/README.md",
        line,
        target,
        reason: "target does not exist",
      });
      assert.deepEqual(checkRepository(root).issues, [
        broken(1, "guide%5C.md"),
        broken(2, "docs%5C/guide.md"),
        broken(3, "guide%5C.md"),
        broken(5, "guide%5C.md"),
        broken(7, "guide\\\\.md"),
      ]);
    },
  );
});

test("reads a reference definition whose label spans lines or holds escaped brackets", () => {
  // GitHub links a label to each definition below. A label may hold line endings and a
  // bracket only when it is escaped; a backslash before a line ending is literal. The
  // escaped `](` on line 15 is label text, not an inline link. GitHub reads a label of up
  // to 1,000 characters, so it links line 19 but not line 21. It strips the indentation
  // of each continuation line before counting, as on line 24, and a line that holds only
  // a code span or a comment is label text, not a blank line.
  const markdown = [
    "[foo",
    "bar]: missing.md",
    "",
    "[a\\]b]: missing.md",
    "",
    "[a",
    "b",
    "c]: missing.md",
    "",
    "[a\\",
    "b\\[c]: missing.md",
    "",
    "  [a",
    "    b]: missing.md",
    "[a\\](ok.md)",
    "c]: missing.md",
    "",
    "[a\\\\]: missing.md",
    `[${"a".repeat(1_000)}]: missing.md`,
    "",
    `[${"a".repeat(1_001)}]: missing.md`,
    "",
    "[h",
    `${" ".repeat(1_200)}i]: missing.md`,
    "",
    "[j",
    "`x`",
    "k]: missing.md",
    "",
    "[l",
    "    <!-- c -->",
    "m]: missing.md",
    "",
    "[n\u00a0o]: missing.md",
    "",
    "[e[f]: missing.md",
  ].join("\n");
  assert.deepEqual(brokenTargets(markdown), [
    missing(1),
    missing(4),
    missing(6),
    missing(10),
    missing(13),
    missing(15),
    missing(18),
    missing(19),
    missing(23),
    missing(26),
    missing(30),
    missing(34),
  ]);
});

test("starts a reference definition only after a CommonMark line ending", () => {
  for (const separator of ["\u2028", "\u2029"]) {
    assert.deepEqual(brokenTargets(`text${separator}[d]: missing.md`), []);
  }
});

test("reports a destination that contains another link opener instead of checking either", () => {
  // GitHub renders only the inner link of `[a](x[c](missing.md)`, because the outer one has
  // no closing parenthesis, and only the outer link of `[b](<y [c](ok.md)>)`. Scanning
  // resumes after each destination, so one that holds `](` is reported, not checked.
  const nested = (line: number, target: string) => ({
    line,
    target,
    reason: "destination contains another link opener",
  });
  assert.deepEqual(
    brokenTargets(
      [
        "[a](x[c](missing.md)",
        "",
        "[b](<y [c](ok.md)>)",
        "",
        "[d]: z](ok.md)",
      ].join("\n"),
    ),
    [
      nested(1, "x[c](missing.md)"),
      nested(3, "y [c](ok.md)"),
      nested(5, "z](ok.md)"),
    ],
  );
  // An angle-bracket destination ends at the first unescaped `>`, and there is no link when
  // an unescaped line ending or `<` comes first. The text after the `<`, including a
  // definition after a blank line, is then still read. As GitHub renders it, a backslash
  // there escapes any character, including a line ending: the destinations on lines 7 and
  // 10 link to `missing%5C%0A.md`. GitHub ends such a destination where a block such as a
  // heading interrupts the paragraph, though, so it is reported instead of checked, and
  // the text after its `<` is read: GitHub renders line 14 as a heading and links `[y]` to
  // the definition on line 15.
  const continued = (line: number, target: string) => ({
    line,
    target,
    reason: "destination continues past a line ending",
  });
  assert.deepEqual(
    brokenTargets(
      [
        "[a](<x [c](missing.md)",
        "[b](<y",
        "",
        "[d]: missing.md",
        ">) [e](<ok.md>) [f](<missing.md>)",
        "[g](<x\\>missing.md>) [h](<ok.md<x>)",
        "[i](<missing\\",
        ".md>)",
        "",
        "[k]: <missing\\",
        ".md>",
        "",
        "[x](<#\\",
        "# h\\",
        '[ref]: missing.md ">"',
        "",
        "[y][ref]",
      ].join("\n"),
    ),
    [
      missing(1),
      missing(4),
      missing(5),
      { line: 6, target: "x\\>missing.md", reason: "target does not exist" },
      continued(7, "missing\\\n.md"),
      continued(10, "missing\\\n.md"),
      continued(13, '#\\\n# h\\\n[ref]: missing.md "'),
      missing(15),
    ],
  );
});

test("reads a reference definition on the line where a destination after a line ending starts", () => {
  // An inline opener may skip line endings before its destination. GitHub renders both
  // definitions below as links to `missing.md`; the first destination resolves to the
  // file's directory and the second does not exist.
  assert.deepEqual(
    brokenTargets(
      [
        "# Title ](",
        "[a/..#]: missing.md",
        "",
        "Text ](",
        "",
        "  [d]: missing.md",
        "",
        "[x][a/..#] [y][d]",
      ].join("\n"),
    ),
    [
      missing(2),
      { line: 4, target: "[d]:", reason: "target does not exist" },
      missing(6),
    ],
  );
});

test("scans repeated link openers in linear time", async (t) => {
  // Before each destination was scanned once, the first two files took seconds and 20,000
  // `](` openers on one line ran out of memory. A scan that does not stop at the next `<`,
  // or that rescans a destination's line more than once, is quadratic in the others.
  const timed = (markdown: string, lines: number[]) =>
    repository({ "README.md": markdown }, (root) =>
      assert.deepEqual(
        checkWithinBudget(root).issues.map((issue) =>
          "line" in issue ? issue.line : 0,
        ),
        lines,
      ),
    );
  await t.test("repeated `](` on one line", () =>
    timed(`[a](${"](".repeat(5_000)}\n[z](missing.md)`, [1, 2]),
  );
  await t.test("lines of `](<` before a distant `>`", () =>
    timed(`${"](<x\n".repeat(5_000)}>\n[z](missing.md)`, [5_002]),
  );
  await t.test("repeated `](<` on one line", () =>
    timed(`${"](<".repeat(100_000)}\n[z](missing.md)`, [2]),
  );
  await t.test("repeated `](` after a line ending", () =>
    timed(`[a](\n${"](".repeat(100_000)}\n[z](missing.md)`, [1, 2, 3]),
  );
  await t.test("lines that open a definition label", () =>
    timed(`${"[a\\]\n".repeat(100_000)}\n[z](missing.md)`, [100_002]),
  );
  // A run of spaces read as more than one step could be split in exponentially many ways.
  await t.test("a definition label with a run of spaces", () =>
    timed(`[a${" ".repeat(30)}b\n[z](missing.md)`, [2]),
  );
  // A regular expression with a repeated group overflowed the call stack here, so this
  // case checks only that the scan completes.
  await t.test("one long `](<` destination", () =>
    repository(
      { "README.md": `](<${"a".repeat(12_000_000)}\n[z](missing.md)` },
      (root) =>
        assert.deepEqual(
          checkRepository(root).issues.map((issue) =>
            "line" in issue ? issue.line : 0,
          ),
          [2],
        ),
    ),
  );
  await t.test("one long definition label", () =>
    repository(
      { "README.md": `[${"a".repeat(12_000_000)}\n\n[z](missing.md)` },
      (root) =>
        assert.deepEqual(
          checkRepository(root).issues.map((issue) =>
            "line" in issue ? issue.line : 0,
          ),
          [3],
        ),
    ),
  );
});

test("ends a link destination only at a space, tab or line ending", () => {
  // GitHub's renderer keeps these characters in a destination, rendering NUL as U+FFFD,
  // so each link is broken. Ending the target at one would check an existing path.
  const broken = (line: number, target: string) => ({
    line,
    target,
    reason: "target does not exist",
  });
  for (const space of [
    "\u00a0",
    "\u2028",
    "\u3000",
    "\0",
    "\x01",
    "\v",
    "\f",
  ]) {
    assert.deepEqual(
      brokenTargets(
        [
          `[x](ok.md${space}missing.md)`,
          `[d]: ok.md${space}missing.md`,
          `[e]:${space}ok.md`,
        ].join("\n"),
      ),
      [
        broken(1, `ok.md${space}missing.md`),
        broken(2, `ok.md${space}missing.md`),
        broken(3, `${space}ok.md`),
      ],
    );
  }
  for (const space of ["\u00a0", "\u2028", "\u3000", "\0", "\x01"]) {
    assert.deepEqual(brokenTargets(`[y](${space}ok.md)`), [
      broken(1, `${space}ok.md`),
    ]);
  }
  // GitHub skips a vertical tab or form feed before an inline link's destination.
  for (const space of ["\v", "\f"]) {
    assert.deepEqual(
      brokenTargets(`[y](${space}ok.md) [z](${space}missing.md)`),
      [missing(1)],
    );
  }
  assert.deepEqual(
    brokenTargets(
      ['[x](ok.md "title") [y](\tok.md\t"title")', "[z](", "ok.md", ")"].join(
        "\n",
      ),
    ),
    [],
  );
});

test("reports a local destination containing a character reference instead of checking it literally", () => {
  repository(
    {
      "README.md": [
        "[named](a&amp;b.md)",
        "[decimal](<a&#38;b.md>)",
        "[hex]: a&#x26;b.md",
        "[scheme](&#104;ttps://example.invalid)",
        "[escaped](a\\&amp;b.md)",
        "[query](a&amp;b.md?x=&amp;)",
      ].join("\n"),
      "Example.csproj":
        '<Project><None Include="a&#38;b.md;a&amp;b.md" /></Project>',
      "a&amp;b.md": "",
      "a&#38;b.md": "",
      "a&#x26;b.md": "",
    },
    (root) => {
      const unsupported = (file: string, line: number, target: string) => ({
        file,
        line,
        target,
        reason: "character references are not supported",
      });
      assert.deepEqual(checkRepository(root).issues, [
        unsupported("Example.csproj", 1, "a&#38;b.md;a&amp;b.md"),
        unsupported("README.md", 1, "a&amp;b.md"),
        unsupported("README.md", 2, "a&#38;b.md"),
        unsupported("README.md", 3, "a&#x26;b.md"),
        unsupported("README.md", 4, "&#104;ttps://example.invalid"),
        unsupported("README.md", 6, "a&amp;b.md?x=&amp;"),
      ]);
    },
  );
});

test("reports a source that is not valid UTF-8 and reads past a UTF-8 byte order mark", () => {
  // MSBuild reads a project file with a UTF-16 or UTF-32 byte order mark, which decoding
  // as UTF-8 would turn into a file without references. GitHub skips a UTF-8 byte order
  // mark, so a reference definition can start right after it.
  const project = '<Project><Compile Include="missing.cs" /></Project>';
  const utf16 = (text: string) => Buffer.from(`\ufeff${text}`, "utf16le");
  const utf32 = (text: string, bigEndian: boolean) => {
    const units = [...`\ufeff${text}`].map((char) => char.codePointAt(0)!);
    const bytes = Buffer.alloc(units.length * 4);
    units.forEach((unit, index) =>
      bigEndian
        ? bytes.writeUInt32BE(unit, index * 4)
        : bytes.writeUInt32LE(unit, index * 4),
    );
    return bytes;
  };
  repository({}, (root) => {
    const sources: Record<string, Buffer> = {
      "Latin1.md": Buffer.from("[x](caf\u00e9.md)", "latin1"),
      "Utf16.csproj": utf16(project),
      "Utf16.md": utf16("[x](missing.md)"),
      "Utf16Big.props": utf16(project).swap16(),
      "Utf32.targets": utf32(project, false),
      "Utf32Big.csproj": utf32(project, true),
      "Utf8Bom.md": Buffer.from("\ufeff[d]: missing.md\n[x](caf\u00e9.md)"),
      "caf\u00e9.md": Buffer.from(""),
    };
    for (const [path, bytes] of Object.entries(sources))
      writeFileSync(join(root, path), bytes);
    const notUtf8 = (file: string) => ({
      file,
      reason: "source is not valid UTF-8",
    });
    assert.deepEqual(checkRepository(root).issues, [
      notUtf8("Latin1.md"),
      notUtf8("Utf16.csproj"),
      notUtf8("Utf16.md"),
      notUtf8("Utf16Big.props"),
      notUtf8("Utf32.targets"),
      notUtf8("Utf32Big.csproj"),
      {
        file: "Utf8Bom.md",
        line: 1,
        target: "missing.md",
        reason: "target does not exist",
      },
    ]);
  });
});

test("reads a project reference after a quoted attribute value that contains a closing bracket", () => {
  repository(
    {
      "Example.csproj": [
        "<Project><ItemGroup>",
        '<None Label="a>b" Include="missing.json" />',
        "<Compile Label='<x>' Include='missing.cs' />",
        '<None Note="Include=\'ok.json\'" Include="missing.txt" />',
        '<None Note="x" Data-Include="missing.json" />',
        `<None Label='<Compile Include="missing.cs" />' Include="ok.json" />`,
        '<None Include="unterminated.json />',
        "</ItemGroup></Project>",
      ].join("\n"),
      "ok.json": "{}",
    },
    (root) => {
      assert.deepEqual(checkRepository(root).issues, [
        {
          file: "Example.csproj",
          line: 2,
          target: "missing.json",
          reason: "target does not exist",
        },
        {
          file: "Example.csproj",
          line: 3,
          target: "missing.cs",
          reason: "target does not exist",
        },
        {
          file: "Example.csproj",
          line: 4,
          target: "missing.txt",
          reason: "target does not exist",
        },
        {
          file: "Example.csproj",
          line: 7,
          target: "<None",
          reason: "start tag is not well-formed",
        },
      ]);
    },
  );
});

test("checks item and solution project elements whose names differ in case, as MSBuild reads them", () => {
  // MSBuild matches item types and a solution's Project element case-insensitively, but
  // rejects other casings of a project file's Import and of attribute names.
  repository(
    {
      "Example.slnx": '<Solution><PROJECT Path="missing.csproj" /></Solution>',
      "Example.csproj": [
        "<Project><ItemGroup>",
        '<compile Include="missing.cs" />',
        '<PROJECTREFERENCE Include="missing.csproj" />',
        '<none Include="ok.json;missing.json" />',
        '<content Include="missing.txt" />',
        '<embeddedResource Include="missing.resx" />',
        '<additionalfiles Include="missing.xml" />',
        "</ItemGroup></Project>",
      ].join("\n"),
      "ok.json": "{}",
    },
    (root) => {
      const result = checkRepository(root);
      assert.deepEqual(
        result.issues.map((issue) =>
          "line" in issue ? `${issue.line}: ${issue.target}` : issue.reason,
        ),
        [
          "2: missing.cs",
          "3: missing.csproj",
          "4: missing.json",
          "5: missing.txt",
          "6: missing.resx",
          "7: missing.xml",
          "1: missing.csproj",
        ],
      );
      assert.equal(result.projectTargets, 8);
    },
  );
});

test("numbers project-file lines at CR and CRLF line endings, as MSBuild does", () => {
  // MSBuild counts CR, CRLF and LF each as one line ending: an invalid item in place of the
  // None element below is reported on line 5 of each file. Counting only LF put the
  // CR-only references on line 1.
  const lines = [
    "<Project>",
    "<!-- a",
    " b -->",
    "<ItemGroup>",
    '<None Include="missing.json" />',
    "</ItemGroup></Project>",
  ];
  repository(
    {
      "Cr.props": lines.join("\r"),
      "Crlf.props": lines.join("\r\n"),
      "Mixed.props": [lines.slice(0, 3).join("\r"), ...lines.slice(3)].join(
        "\n",
      ),
      "Doctype.props": ["<!-- a", "-->", "<!DOCTYPE Project>"].join("\r"),
    },
    (root) => {
      assert.deepEqual(
        checkRepository(root).issues.map((issue) =>
          "line" in issue ? `${issue.file}:${issue.line}` : issue.file,
        ),
        ["Cr.props:5", "Crlf.props:5", "Doctype.props:3", "Mixed.props:5"],
      );
    },
  );
});

test("reads comment syntax inside CDATA sections and processing instructions as text", () => {
  // MSBuild evaluates each reference here; the sections around it are property values.
  repository(
    {
      "Example.csproj": [
        "<Project>",
        "<PropertyGroup><A><![CDATA[<!--]]></A></PropertyGroup>",
        '<ItemGroup><ProjectReference Include="missing.csproj" /></ItemGroup>',
        "<PropertyGroup><B><![CDATA[-->]]></B></PropertyGroup>",
        "<PropertyGroup><C><?note <!--?></C></PropertyGroup>",
        '<ItemGroup><None Include="missing.json" /></ItemGroup>',
        "<PropertyGroup><D><?note -->?></D></PropertyGroup>",
        "<!-- <![CDATA[ -->",
        '<ItemGroup><Compile Include="missing.cs" /></ItemGroup>',
        "<!-- ]]> -->",
        '<PropertyGroup><E><![CDATA[<None Include="text.json" />]]></E></PropertyGroup>',
        "</Project>",
      ].join("\n"),
    },
    (root) => {
      const missingProjectTarget = (line: number, target: string) => ({
        file: "Example.csproj",
        line,
        target,
        reason: "target does not exist",
      });
      assert.deepEqual(checkRepository(root).issues, [
        missingProjectTarget(3, "missing.csproj"),
        missingProjectTarget(6, "missing.json"),
        missingProjectTarget(9, "missing.cs"),
      ]);
    },
  );
});

test("reports a project file with a document type declaration instead of reading it", () => {
  // An entity value may contain comment syntax, and declarations can change what MSBuild reads.
  repository(
    {
      "Example.csproj": [
        "<!-- <!DOCTYPE ignored> -->",
        '<!DOCTYPE Project [ <!ENTITY x "<!--"> ]>',
        '<Project><ItemGroup><ProjectReference Include="missing.csproj" /></ItemGroup>',
        "<!-- --></Project>",
      ].join("\n"),
      "Commented.props":
        '<!-- <!DOCTYPE Project> --><Project><None Include="missing.json" /></Project>',
    },
    (root) => {
      assert.deepEqual(checkRepository(root).issues, [
        {
          file: "Commented.props",
          line: 1,
          target: "missing.json",
          reason: "target does not exist",
        },
        {
          file: "Example.csproj",
          line: 2,
          target: "<!DOCTYPE",
          reason: "document type declarations are not supported",
        },
      ]);
    },
  );
});

test("numbers lines in linear time for large Markdown and project files", () => {
  // Each file has 4,000 references among 200,000 lines. Counting each reference's line
  // from the start of its file took about 22 seconds here; one pass takes under 0.5.
  const references = 4_000;
  const gap = "\n".repeat(50);
  const lines = references * 50;
  repository(
    {
      "README.md":
        `[x](ok.md) [y](ok.md)${gap}`.repeat(references) + "[z](missing.md)",
      "Example.props":
        `<Project>\n${`<None Include="ok.md" />${gap}`.repeat(references)}` +
        '<None Include="missing.md" /></Project>',
      "ok.md": "",
    },
    (root) => {
      const result = checkWithinBudget(root);
      assert.deepEqual(result.issues, [
        {
          file: "Example.props",
          line: lines + 2,
          target: "missing.md",
          reason: "target does not exist",
        },
        {
          file: "README.md",
          line: lines + 1,
          target: "missing.md",
          reason: "target does not exist",
        },
      ]);
      assert.equal(result.markdownTargets, 2 * references + 1);
      assert.equal(result.projectTargets, references + 1);
    },
  );
});

test("blanks unclosed project-file comments, CDATA sections and processing instructions in linear time", () => {
  // Searching for the end of every unclosed opener is quadratic in their number: the scans
  // before one pass, with or without processing instructions, ran past the time budget for
  // this file. One pass takes milliseconds.
  repository(
    {
      "Unclosed.props":
        '<Project><None Include="missing.json" />' +
        "<!--<?<![CDATA[".repeat(90_000),
    },
    (root) =>
      assert.deepEqual(checkWithinBudget(root).issues, [
        {
          file: "Unclosed.props",
          line: 1,
          target: "missing.json",
          reason: "target does not exist",
        },
      ]),
  );
});

test("rejects nonportable paths and directories populated only by ignored build output", () => {
  repository(
    {
      ".gitignore": "obj/\n",
      "obj/generated.cs": "",
      "README.md": [
        "[generated](obj/generated.cs)",
        "[retired](obj/)",
        "[outside](../outside.md)",
        "[absolute](/tmp/local.md)",
        "[bad encoding](bad%zz.md)",
        "[source](src/)",
      ].join("\n"),
      "src/code.cs": "",
    },
    (root) => {
      const result = checkRepository(root);
      assert.equal(result.issues.length, 5);
      assert.match(
        result.issues[0]!.reason,
        /no tracked or non-ignored source/,
      );
      assert.match(
        result.issues[1]!.reason,
        /no tracked or non-ignored source/,
      );
      assert.match(result.issues[2]!.reason, /inside the repository/);
      assert.match(result.issues[3]!.reason, /relative/);
      assert.match(result.issues[4]!.reason, /invalid URI/);
    },
  );
});

test("checks literal solution, project, imported props and linked fixture paths without evaluating MSBuild", () => {
  repository(
    {
      "Example.slnx":
        '<Solution><Project Path="src/Example.csproj" /></Solution>',
      "src/Example.csproj": [
        "<Project><ItemGroup>",
        '<ProjectReference Include="..\\other\\Other.csproj" />',
        "<Compile Include='../Support.cs' />",
        '<None Include="../fixtures/a.json;../fixtures/b.json" />',
        '<Content Include="../fixtures/a&amp;b.json" />',
        '<Compile Include="$(Shared)/dynamic.cs" />',
        '<Compile Include="../**/*.cs" />',
        '<!-- <None Include="missing.json" /> -->',
        '</ItemGroup><Import Project="../Shared.props" /></Project>',
      ].join("\n"),
      "other/Other.csproj": "<Project />",
      "Shared.props":
        '<Project><ItemGroup><AdditionalFiles Include="missing.txt" /></ItemGroup></Project>',
      "Support.cs": "",
      "fixtures/a.json": "{}",
      "fixtures/b.json": "{}",
      "fixtures/a&b.json": "{}",
    },
    (root) => {
      const result = checkRepository(root);
      assert.equal(result.projectTargets, 8);
      assert.equal(result.skippedProjectExpressions, 2);
      assert.deepEqual(result.issues, [
        {
          file: "Shared.props",
          line: 1,
          target: "missing.txt",
          reason: "target does not exist",
        },
      ]);
    },
  );
});

test("reports a linked source without reading it, wherever the link resolves", () => {
  outsideDirectory(
    {
      "notes.md": "[x](missing.md)",
      "Shared.props": '<Project><Import Project="missing.props" /></Project>',
    },
    (outside) => {
      repository({ "README.md": "[ok](ok.md)", "ok.md": "" }, (root) => {
        symlinkSync(join(outside, "notes.md"), join(root, "notes.md"));
        symlinkSync(join(outside, "Shared.props"), join(root, "Shared.props"));
        symlinkSync("README.md", join(root, "alias.md"));
        symlinkSync("absent.md", join(root, "dangling.md"));
        const result = checkRepository(root);
        assert.deepEqual(result.issues, [
          { file: "Shared.props", reason: unreadSource },
          { file: "alias.md", reason: unreadSource },
          { file: "dangling.md", reason: unreadSource },
          { file: "notes.md", reason: unreadSource },
        ]);
        assert.equal(result.markdownTargets, 1);
        assert.equal(result.projectTargets, 0);

        const run = spawnSync(
          process.execPath,
          [fileURLToPath(new URL("check-references.ts", import.meta.url))],
          { cwd: root, encoding: "utf8" },
        );
        assert.equal(run.status, 1);
        assert.match(
          run.stderr,
          new RegExp(`^notes\\.md: ${unreadSource}$`, "m"),
        );
        assert.match(run.stdout, /4 broken references/);
      });
    },
  );
});

test("rejects a linked target that resolves outside the repository or to unowned output", () => {
  outsideDirectory(
    { "secret.txt": "", "data.json": "{}", "shared/a.txt": "" },
    (outside) => {
      repository(
        {
          ".gitignore": "obj/\n",
          "obj/generated.txt": "",
          "README.md": [
            "[outside](outside.txt)",
            "[generated](generated.txt)",
            "[dangling](dangling.txt)",
            "[shared](shared/)",
          ].join("\n"),
          "Example.csproj": '<Project><None Include="data.json" /></Project>',
        },
        (root) => {
          symlinkSync(join(outside, "secret.txt"), join(root, "outside.txt"));
          symlinkSync(join(outside, "data.json"), join(root, "data.json"));
          symlinkSync(join(outside, "shared"), join(root, "shared"));
          symlinkSync("obj/generated.txt", join(root, "generated.txt"));
          symlinkSync("absent.txt", join(root, "dangling.txt"));
          assert.deepEqual(checkRepository(root).issues, [
            {
              file: "Example.csproj",
              line: 1,
              target: "data.json",
              reason: "target resolves outside the repository",
            },
            {
              file: "README.md",
              line: 1,
              target: "outside.txt",
              reason: "target resolves outside the repository",
            },
            {
              file: "README.md",
              line: 2,
              target: "generated.txt",
              reason: "target has no tracked or non-ignored source",
            },
            {
              file: "README.md",
              line: 3,
              target: "dangling.txt",
              reason: "target does not exist",
            },
            {
              file: "README.md",
              line: 4,
              target: "shared/",
              reason: "target resolves outside the repository",
            },
          ]);
        },
      );
    },
  );
});

test("accepts ordinary targets and linked targets that resolve to owned files inside the repository", () => {
  repository(
    {
      "README.md": [
        "[alias](data/alias.json)",
        "[guide](docs/guide.md)",
        "[docs](docs/)",
      ].join("\n"),
      "docs/guide.md": "[payload](../data/payload.json)",
      "data/payload.json": "{}",
      "src/Example.csproj":
        '<Project><None Include="../data/alias.json;../data/payload.json" /></Project>',
    },
    (root) => {
      symlinkSync("payload.json", join(root, "data/alias.json"));
      const result = checkRepository(root);
      assert.deepEqual(result.issues, []);
      assert.equal(result.markdownTargets, 4);
      assert.equal(result.projectTargets, 2);
    },
  );
});

test("CLI rejects a deleted indexed target and includes new untracked documentation", () => {
  repository({ "old.md": "", "README.md": "[old](old.md)" }, (root) => {
    execFileSync("git", ["add", "old.md", "README.md"], { cwd: root });
    unlinkSync(join(root, "old.md"));
    writeFileSync(join(root, "new.md"), "[missing](missing.md)");
    const run = spawnSync(
      process.execPath,
      [fileURLToPath(new URL("check-references.ts", import.meta.url))],
      {
        cwd: root,
        encoding: "utf8",
      },
    );
    assert.equal(run.status, 1);
    assert.match(run.stderr, /README\.md:1: old\.md: target does not exist/);
    assert.match(run.stderr, /new\.md:1: missing\.md: target does not exist/);
    assert.match(run.stdout, /2 broken references/);
  });
});

test("CLI renders each issue and error on one line with control characters and workflow commands escaped", (t) => {
  const cli = fileURLToPath(new URL("check-references.ts", import.meta.url));
  repository(
    {
      "README.md": [
        "[x](<miss\u2028ing\x1b.md>)",
        "[y](missing.md##[warning]forged)",
      ].join("\n"),
      "Example.csproj":
        '<Project><None Include="miss\r\ning\x1b.json" /></Project>',
      "docs/a\r\nb\x1b[31m.md": "[x](missing.md)",
      "docs/##[error]y.md": "[x](missing.md)",
      "::error::forged.md": "[x](missing.md)",
      " ::notice::spaced.md": "[x](missing.md)",
    },
    (root) => {
      const run = spawnSync(process.execPath, [cli], {
        cwd: root,
        encoding: "utf8",
      });
      assert.equal(run.status, 1);
      assert.equal(
        run.stderr,
        [
          "\\u{20}::notice::spaced.md:1: missing.md: target does not exist",
          "\\u{3a}:error::forged.md:1: missing.md: target does not exist",
          "Example.csproj:1: miss\\u{d}\\u{a}ing\\u{1b}.json: target does not exist",
          "README.md:1: miss\\u{2028}ing\\u{1b}.md: target does not exist",
          "README.md:2: missing.md#\\u{23}[warning]forged: target does not exist",
          "docs/#\\u{23}[error]y.md:1: missing.md: target does not exist",
          "docs/a\\u{d}\\u{a}b\\u{1b}[31m.md:1: missing.md: target does not exist",
          "",
        ].join("\n"),
      );
      assert.match(run.stdout, /7 broken references/);
    },
  );
  if (process.getuid?.() === 0) {
    t.skip("root reads files without permission");
    return;
  }
  repository({ "locked\r\n\x1b.md": "" }, (root) => {
    chmodSync(join(root, "locked\r\n\x1b.md"), 0o000);
    const run = spawnSync(process.execPath, [cli], {
      cwd: root,
      encoding: "utf8",
    });
    assert.equal(run.status, 1);
    assert.match(
      run.stderr,
      /^EACCES: permission denied, open '[^\n]*\/locked\\u\{d\}\\u\{a\}\\u\{1b\}\.md'\n$/,
    );
  });
});

test("CLI fails and escapes each line Git writes to standard error while listing files", () => {
  // Git does not follow a linked .gitignore. It names the unread file without quoting it,
  // so a line ending in the directory name starts a new line of the warning.
  repository({ "README.md": "[ok](ok.md)", "ok.md": "" }, (root) => {
    const directory = join(root, "a\n::error::forged");
    mkdirSync(directory);
    symlinkSync("../ok.md", join(directory, ".gitignore"));
    const run = spawnSync(
      process.execPath,
      [fileURLToPath(new URL("check-references.ts", import.meta.url))],
      { cwd: root, encoding: "utf8", env: { ...process.env, LC_ALL: "C" } },
    );
    assert.equal(run.status, 1);
    assert.equal(
      run.stderr,
      [
        "git ls-files: warning: unable to access 'a",
        "git ls-files: ::error::forged/.gitignore': Too many levels of symbolic links",
        "",
      ].join("\n"),
    );
    assert.match(
      run.stdout,
      /0 broken references\. Git wrote 2 lines to standard error\.$/m,
    );
  });
});

test("CLI discovers the repository from a subdirectory and passes for portable source links", () => {
  repository(
    { "docs/README.md": "[source](../source.cs)", "source.cs": "" },
    (root) => {
      const run = spawnSync(
        process.execPath,
        [fileURLToPath(new URL("check-references.ts", import.meta.url))],
        {
          cwd: join(root, "docs"),
          encoding: "utf8",
        },
      );
      assert.equal(run.status, 0, run.stderr);
      assert.match(run.stdout, /1 local Markdown targets.*0 broken references/);
    },
  );
});
