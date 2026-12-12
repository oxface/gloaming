import { spawnSync } from "node:child_process";
import {
  existsSync,
  lstatSync,
  readFileSync,
  realpathSync,
  statSync,
} from "node:fs";
import {
  dirname,
  extname,
  isAbsolute,
  relative,
  resolve,
  sep,
} from "node:path";

type Reference = {
  target: string;
  line: number;
  markdown: boolean;
  definition?: boolean;
  // Set when extraction cannot tell which target the reference names.
  reason?: string;
};
// A source that cannot be read safely has no line or target.
type ReferenceIssue =
  | { file: string; line: number; target: string; reason: string }
  | { file: string; reason: string };

// Markdown and MSBuild decode character references before using a path. The check has
// no entity table, so it reports such a target instead of checking its literal text.
const unsupportedReference = "character references are not supported";

const utf8 = new TextDecoder("utf-8", { fatal: true });

// The repository-relative path a filesystem path resolves to after following every
// symbolic link, or undefined when it resolves outside the repository.
function resolvedInside(realRoot: string, path: string): string | undefined {
  const resolved = relative(realRoot, realpathSync(path));
  return isAbsolute(resolved) ||
    resolved === ".." ||
    resolved.startsWith(`..${sep}`)
    ? undefined
    : resolved.split(sep).join("/");
}

// Blank CommonMark code spans in linear time. An opening backtick run closes on the
// next run of exactly its length; a backslash escapes the first backtick of an opener.
function blankCodeSpans(line: string): string {
  const runs = [...line.matchAll(/`+/g)].map((run) => ({
    start: run.index,
    end: run.index + run[0].length,
  }));
  const byLength = new Map<number, { runs: number[]; next: number }>();
  runs.forEach(({ start, end }, index) => {
    const closers = byLength.get(end - start) ?? { runs: [], next: 0 };
    closers.runs.push(index);
    byLength.set(end - start, closers);
  });
  let output = "";
  let copied = 0;
  for (let index = 0; index < runs.length; index++) {
    let { start, end } = runs[index]!;
    let escapes = 0;
    while (line[start - escapes - 1] === "\\") escapes++;
    if (escapes % 2 === 1) start++;
    const closers = byLength.get(end - start);
    if (!closers) continue;
    while (
      closers.next < closers.runs.length &&
      closers.runs[closers.next]! <= index
    )
      closers.next++;
    if (closers.next === closers.runs.length) continue;
    index = closers.runs[closers.next]!;
    end = runs[index]!.end;
    output += line.slice(copied, start) + " ".repeat(end - start);
    copied = end;
  }
  return output + line.slice(copied);
}

// Preserve line numbers while removing examples that do not declare live links.
function markdownProse(source: string): string {
  let fence: { marker: string; length: number } | undefined;
  let comment = false;
  return source
    .split("\n")
    .map((line) => {
      // A fence marker inside a block-level HTML comment is comment text; the
      // comment itself is blanked after the lines are joined.
      if (comment) {
        comment = !line.includes("-->");
        return line;
      }
      const opening = fence ? undefined : /^ {0,3}<!--/.test(line);
      // The closing `-->` may overlap the opener, as in `<!-->`.
      if (opening && !line.includes("-->")) {
        comment = true;
        return line;
      }
      // The line has no LF, CR or CRLF left, so a Unicode line or paragraph separator,
      // which does not end a CommonMark line, belongs to the info string.
      const marker = /^ {0,3}(`{3,}|~{3,})(.*)$/s.exec(line);
      if (fence) {
        if (
          marker &&
          marker[1]![0] === fence.marker &&
          marker[1]!.length >= fence.length &&
          // CommonMark: only spaces and tabs may follow a closing fence.
          /^[ \t]*$/.test(marker[2]!)
        ) {
          fence = undefined;
        }
        return "";
      }
      // CommonMark: a backtick fence's info string cannot contain a backtick.
      if (marker && !(marker[1]![0] === "`" && marker[2]!.includes("`"))) {
        fence = { marker: marker[1]![0]!, length: marker[1]!.length };
        return "";
      }
      return blankCodeSpans(line);
    })
    .join("\n")
    .replace(/<!--(?:-?>|[\s\S]*?-->)/g, (match) =>
      match.replace(/[^\n]/g, " "),
    );
}

// The line of each offset, for offsets that never decrease. LF, CRLF and a lone CR each end
// a line, as in XML and CommonMark. The cursor counts each line ending once, so numbering
// every reference in a file takes linear time.
function lineCounter(text: string): (offset: number) => number {
  let line = 1;
  let cursor = 0;
  return (offset) => {
    for (; cursor < offset; cursor++)
      if (
        text[cursor] === "\n" ||
        (text[cursor] === "\r" && text[cursor + 1] !== "\n")
      )
        line++;
    return line;
  };
}

function markdownReferences(source: string): Reference[] {
  // CommonMark ends a line at LF, CRLF or CR.
  const prose = markdownProse(source.replace(/\r\n?/g, "\n"));
  const lineAt = lineCounter(prose);
  const references: Reference[] = [];
  // A definition destination may follow one line ending and its indentation. Only LF
  // starts a line here: JavaScript's multiline `^` would also match after U+2028 and
  // U+2029. A destination ends only at a space, tab or line ending. Other characters
  // stay in the target, as GitHub's renderer keeps them: Unicode whitespace, vertical
  // tab, form feed and other control characters, and NUL as U+FFFD. Ending the target
  // at one would check a shorter, existing path. GitHub does skip a vertical tab or form
  // feed before an inline link's destination, though not before a definition's.
  // A definition label, as GitHub's renderer reads it, holds at most 1,000 characters
  // and no unescaped bracket, though it may span lines. GitHub does not count the
  // indentation of a continuation line, so each run of spaces, tabs and line endings is
  // one step of the pattern; a lookahead capture matches the whole run, so it can be read
  // in only one way. The pattern then allows 1,000 steps, which admits every such label
  // and keeps the repeated group from overflowing the call stack. A blank line ends a
  // label in GitHub, but a line holding only a code span or comment is blanked here, so
  // a label is read across blank lines: such text may be checked although GitHub does
  // not link it. An attempt from one line start stops at the next unescaped `[`, so label
  // scans never overlap.
  const opener =
    /\]\([ \t\n\v\f]*|(?<![^\n]) {0,3}\[(?:[^\\[\]\n \t]|\\[^\n]|\\(?=\n)|(?=([ \t\n]+))\1){1,1000}\]:[ \t]*(?:\n[ \t]*)?/g;
  // An angle-bracket destination holds no unescaped line ending, `<` or `>`. As GitHub's
  // renderer reads it, a backslash there escapes the next character, whatever it is. An
  // opener's `<` follows `(`, `:` or whitespace, never a backslash, so the scan from one
  // `<` stops at the next opener's `<` and scans from successive openers never overlap.
  for (let match; (match = opener.exec(prose));) {
    const start = opener.lastIndex;
    // An opener may skip a line ending before its destination, and a reference definition
    // may start that line. Scanning then resumes at the start of the line rather than
    // after the destination; a later opener cannot return there, so no line is rescanned
    // more than once. Otherwise scanning resumes after the destination. A line ending
    // inside a definition's label, which precedes its last `]`, does not count.
    const lineEnding = match[0].lastIndexOf("\n");
    const lineStart =
      lineEnding < match[0].lastIndexOf("]")
        ? undefined
        : match.index + lineEnding + 1;
    let cursor = start;
    let target: string;
    if (prose[cursor] === "<") {
      let end = cursor + 1;
      for (; end < prose.length; end++) {
        const char = prose[end]!;
        if (char === "\\" && end + 1 < prose.length) end++;
        else if (char === "<" || char === ">" || char === "\n" || char === "\\")
          break;
      }
      target = prose.slice(cursor + 1, end);
      // Without a closing `>` there is no link, and the text after `<` is read. GitHub
      // continues a destination past an escaped line ending only until a block such as a
      // heading interrupts the paragraph, and it strips the next line's indentation. Such
      // a destination is reported instead of checked, and the text after `<` is read too.
      const continued = prose[end] === ">" && target.includes("\n");
      if (continued)
        references.push({
          target,
          line: lineAt(match.index),
          markdown: true,
          reason: "destination continues past a line ending",
        });
      if (prose[end] !== ">" || continued) {
        opener.lastIndex = lineStart ?? opener.lastIndex;
        continue;
      }
      cursor = end + 1;
    } else {
      let depth = 0;
      for (; cursor < prose.length; cursor++) {
        const char = prose[cursor]!;
        // CommonMark escapes only ASCII punctuation; another backslash is literal.
        if (
          char === "\\" &&
          /[!"#$%&'()*+,\-./:;<=>?@[\]^_`{|}~\\]/.test(prose[cursor + 1] ?? "")
        ) {
          cursor++;
          continue;
        }
        if (/[ \t\n]/.test(char) || (char === ")" && depth === 0)) break;
        if (char === "(") depth++;
        if (char === ")") depth--;
      }
      target = prose.slice(start, cursor);
    }
    opener.lastIndex = lineStart ?? cursor;
    references.push({
      target,
      line: lineAt(match.index),
      markdown: true,
      definition: !match[0].startsWith("]"),
      // GitHub renders a link inside a destination when the outer link is incomplete, so a
      // destination holding a link opener could hide a live link. It is reported even when
      // the outer link is complete.
      ...(target.includes("](")
        ? { reason: "destination contains another link opener" }
        : {}),
    });
  }
  return references;
}

// The text that ends each section that project-file parsing blanks.
const xmlSectionEnds: Record<string, string> = {
  "<!--": "-->",
  "<![CDATA[": "]]>",
  "<?": "?>",
};

function projectReferences(source: string): Reference[] {
  // Blank comments, CDATA sections and processing instructions in one pass from the
  // start, so whichever opens first wins: comment syntax inside a CDATA section or
  // processing instruction is text, and CDATA syntax inside a comment is comment text.
  // Their contents are never elements. A document type declaration can hold comment
  // syntax in an entity value and declare values MSBuild reads, so it is reported.
  // Once a section's end is absent, later openers of that kind are skipped unsearched,
  // which keeps the pass linear.
  let xml = "";
  let copied = 0;
  const unclosed = new Set<string>();
  const opener = /<!--|<!\[CDATA\[|<\?|<!DOCTYPE/g;
  for (let open; (open = opener.exec(source));) {
    if (open[0] === "<!DOCTYPE")
      return [
        {
          target: open[0],
          line: lineCounter(source)(open.index),
          markdown: false,
          reason: "document type declarations are not supported",
        },
      ];
    if (unclosed.has(open[0])) continue;
    const close = xmlSectionEnds[open[0]]!;
    const end = source.indexOf(close, open.index + open[0].length);
    if (end < 0) {
      unclosed.add(open[0]);
      continue;
    }
    opener.lastIndex = end + close.length;
    xml +=
      source.slice(copied, open.index) +
      source.slice(open.index, opener.lastIndex).replace(/[^\r\n]/g, " ");
    copied = opener.lastIndex;
  }
  xml += source.slice(copied);
  const references: Reference[] = [];
  const lineAt = lineCounter(xml);
  // A quoted attribute value may contain `>`, so a start tag ends only after its
  // quoted attributes. A tag that does not end there is reported, not skipped. A name
  // inside an earlier start tag, such as in a quoted value, is text rather than a tag.
  const attributes = /(?:\s+[^\s=>]+\s*=\s*(?:"[^"]*"|'[^']*'))*/y;
  const tagEnd = /\s*\/?>/y;
  let scanned = 0;
  // MSBuild matches item element names case-insensitively, and a solution file's Project
  // element too, but rejects any other casing of Import.
  for (const tag of xml.matchAll(
    /<(ProjectReference|Compile|None|Content|EmbeddedResource|AdditionalFiles|Project|Import)(?=[\s/>])/gi,
  )) {
    const element = tag[1]!.toLowerCase();
    if (tag.index < scanned || (element === "import" && tag[1] !== "Import"))
      continue;
    const line = lineAt(tag.index);
    attributes.lastIndex = tag.index + tag[0].length;
    const startTag = attributes.exec(xml)!;
    scanned = tagEnd.lastIndex = attributes.lastIndex;
    if (!tagEnd.test(xml)) {
      references.push({
        target: tag[0],
        line,
        markdown: false,
        reason: "start tag is not well-formed",
      });
      continue;
    }
    const name =
      element === "project"
        ? "Path"
        : element === "import"
          ? "Project"
          : "Include";
    let value: string | undefined;
    for (const attribute of startTag[0].matchAll(
      /\s+([^\s=>]+)\s*=\s*(?:"([^"]*)"|'([^']*)')/g,
    )) {
      if (attribute[1] === name) {
        value = attribute[2] ?? attribute[3];
        break;
      }
    }
    if (!value) continue;
    // Only the five predefined entities are decoded; MSBuild splits the decoded value.
    if (/&(?!(?:quot|apos|lt|gt|amp);)/.test(value)) {
      references.push({
        target: value,
        line,
        markdown: false,
        reason: unsupportedReference,
      });
      continue;
    }
    const decoded = value
      .replace(/&quot;/g, '"')
      .replace(/&apos;/g, "'")
      .replace(/&lt;/g, "<")
      .replace(/&gt;/g, ">")
      .replace(/&amp;/g, "&");
    for (const target of decoded.split(";")) {
      references.push({ target, line, markdown: false });
    }
  }
  return references;
}

export function checkRepository(root: string) {
  const listing = spawnSync(
    "git",
    ["ls-files", "--cached", "--others", "--exclude-standard", "-z"],
    {
      cwd: root,
      encoding: "utf8",
    },
  );
  if (listing.error) throw listing.error;
  if (listing.status !== 0)
    throw new Error(
      `git ls-files exited with ${listing.status ?? listing.signal}: ${listing.stderr.trimEnd()}`,
    );
  // A warning, such as for an unreadable ignore file, can change which paths are owned.
  // It names paths unquoted, so a line ending in a path splits it across lines.
  const gitWarnings = listing.stderr.split("\n").filter(Boolean);
  const paths = listing.stdout.split("\0").filter(Boolean);
  const owned = new Set(
    paths.filter((path) => existsSync(resolve(root, path))),
  );
  // Listed paths that exist as directory entries, including dangling links.
  const present = new Set(
    paths.filter((path) => {
      try {
        lstatSync(resolve(root, path));
        return true;
      } catch {
        return false;
      }
    }),
  );
  const directories = new Set<string>(["."]);
  for (const path of owned) {
    let parent = dirname(path);
    while (parent !== ".") {
      directories.add(parent);
      parent = dirname(parent);
    }
  }
  const issues: ReferenceIssue[] = [];
  const realRoot = realpathSync(root);
  const owns = (path: string) =>
    statSync(resolve(root, path)).isDirectory()
      ? directories.has(path || ".")
      : owned.has(path);
  let markdownTargets = 0;
  let projectTargets = 0;
  let skippedProjectExpressions = 0;
  for (const file of [...present].sort()) {
    const extension = extname(file).toLowerCase();
    if (![".md", ".csproj", ".slnx", ".props", ".targets"].includes(extension))
      continue;
    // Read only a regular file whose resolved path stays in the repository. A link,
    // even one to an owned file or to nothing, is reported instead of being followed.
    const sourcePath = resolve(root, file);
    if (
      !lstatSync(sourcePath).isFile() ||
      resolvedInside(realRoot, sourcePath) === undefined
    ) {
      issues.push({
        file,
        reason: "source is not a regular file inside the repository",
      });
      continue;
    }
    // MSBuild reads a project file with a UTF-16 or UTF-32 byte order mark, so decoding it
    // as UTF-8 would find no references. A source that is not valid UTF-8 is reported
    // instead of decoded with replacement characters. The decoder removes a UTF-8 byte
    // order mark, as MSBuild and GitHub's Markdown renderer skip it.
    let source: string;
    try {
      source = utf8.decode(readFileSync(sourcePath));
    } catch (error) {
      if (!(error instanceof TypeError)) throw error;
      issues.push({ file, reason: "source is not valid UTF-8" });
      continue;
    }
    const references =
      extension === ".md"
        ? markdownReferences(source)
        : projectReferences(source);
    for (const reference of references) {
      let target = reference.target;
      if (reference.reason) {
        issues.push({
          file,
          line: reference.line,
          target,
          reason: reference.reason,
        });
        continue;
      }
      if (reference.markdown) {
        if (reference.definition && !target) {
          issues.push({
            file,
            line: reference.line,
            target,
            reason: "reference definition has no destination",
          });
          continue;
        }
        if (
          !target ||
          target.startsWith("#") ||
          /^(?:[a-z][\w+.-]*:|\/\/)/i.test(target)
        )
          continue;
        // An entity or numeric reference not preceded by an escaping backslash. It may
        // encode `#` or `?`, so the whole destination is checked before it is split.
        if (
          /(?<!\\)(?:\\\\)*&(?:#[0-9]{1,7}|#[xX][0-9a-fA-F]{1,6}|[A-Za-z][A-Za-z0-9]*);/.test(
            target,
          )
        ) {
          issues.push({
            file,
            line: reference.line,
            target,
            reason: unsupportedReference,
          });
          continue;
        }
        // As GitHub's renderer does, remove backslash escapes before reading the target
        // as a URL: an escaped `#` or `?` still ends the path, and a decoded `%5C` is a
        // literal backslash rather than an escape of the character after it.
        target = target
          .replace(/\\([!"#$%&'()*+,\-./:;<=>?@[\]^_`{|}~\\])/g, "$1")
          .split(/[?#]/)[0]!;
        try {
          target = decodeURIComponent(target);
        } catch {
          issues.push({
            file,
            line: reference.line,
            target,
            reason: "invalid URI encoding",
          });
          continue;
        }
        markdownTargets++;
      } else {
        if (/[$@%]\(|[*?]/.test(target)) {
          skippedProjectExpressions++;
          continue;
        }
        target = target.replaceAll("\\", "/");
        projectTargets++;
      }
      const absolute = resolve(root, dirname(file), target);
      const path = relative(root, absolute).split(sep).join("/");
      let reason: string | undefined;
      if (
        isAbsolute(target) ||
        /^[a-z]:/i.test(target) ||
        path === ".." ||
        path.startsWith("../")
      ) {
        reason = "target must be relative and inside the repository";
      } else if (!existsSync(absolute)) {
        reason = "target does not exist";
      } else {
        const resolved = resolvedInside(realRoot, absolute);
        if (resolved === undefined) {
          reason = "target resolves outside the repository";
        } else if (!owns(path) || !owns(resolved)) {
          // The referenced path and the file it resolves to must both be owned, so a
          // link cannot stand in for ignored output.
          reason = "target has no tracked or non-ignored source";
        }
      }
      if (reason)
        issues.push({
          file,
          line: reference.line,
          target: reference.target,
          reason,
        });
    }
  }
  return {
    markdownTargets,
    projectTargets,
    skippedProjectExpressions,
    issues,
    gitWarnings,
  };
}
