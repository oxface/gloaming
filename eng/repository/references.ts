import { execFileSync } from "node:child_process";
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
};
// A source that cannot be read safely has no line or target.
type ReferenceIssue =
  | { file: string; line: number; target: string; reason: string }
  | { file: string; reason: string };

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
      const marker = /^ {0,3}(`{3,}|~{3,})(.*)$/.exec(line);
      if (fence) {
        if (
          marker &&
          marker[1]![0] === fence.marker &&
          marker[1]!.length >= fence.length &&
          marker[2]!.trim() === ""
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

function markdownReferences(source: string): Reference[] {
  const prose = markdownProse(source);
  const references: Reference[] = [];
  // A definition destination may follow one line ending and its indentation.
  for (const match of prose.matchAll(
    /\]\(\s*|^ {0,3}\[[^\]\n]+\]:[ \t]*(?:\n[ \t]*)?/gm,
  )) {
    let cursor = match.index + match[0].length;
    let target = "";
    if (prose[cursor] === "<") {
      const end = prose.indexOf(">", cursor + 1);
      if (end < 0) continue;
      target = prose.slice(cursor + 1, end);
    } else {
      let depth = 0;
      for (; cursor < prose.length; cursor++) {
        const char = prose[cursor]!;
        if (char === "\\" && cursor + 1 < prose.length) {
          target += char + prose[++cursor]!;
          continue;
        }
        if (/\s/.test(char) || (char === ")" && depth === 0)) break;
        if (char === "(") depth++;
        if (char === ")") depth--;
        target += char;
      }
    }
    references.push({
      target,
      line: prose.slice(0, match.index).split("\n").length,
      markdown: true,
      definition: !match[0].startsWith("]"),
    });
  }
  return references;
}

function projectReferences(source: string): Reference[] {
  const xml = source.replace(/<!--[\s\S]*?-->/g, (match) =>
    match.replace(/[^\n]/g, " "),
  );
  const references: Reference[] = [];
  for (const tag of xml.matchAll(
    /<(ProjectReference|Compile|None|Content|EmbeddedResource|AdditionalFiles|Project|Import)\b([^>]+)>/g,
  )) {
    const attribute =
      tag[1] === "Project"
        ? "Path"
        : tag[1] === "Import"
          ? "Project"
          : "Include";
    const value = new RegExp(`\\b${attribute}\\s*=\\s*["']([^"']+)["']`).exec(
      tag[2]!,
    );
    if (!value) continue;
    const decoded = value[1]!
      .replace(/&quot;/g, '"')
      .replace(/&apos;/g, "'")
      .replace(/&lt;/g, "<")
      .replace(/&gt;/g, ">")
      .replace(/&amp;/g, "&");
    for (const target of decoded.split(";")) {
      references.push({
        target,
        line: xml.slice(0, tag.index).split("\n").length,
        markdown: false,
      });
    }
  }
  return references;
}

export function checkRepository(root: string) {
  const paths = execFileSync(
    "git",
    ["ls-files", "--cached", "--others", "--exclude-standard", "-z"],
    {
      cwd: root,
      encoding: "utf8",
    },
  )
    .split("\0")
    .filter(Boolean);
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
    const source = readFileSync(sourcePath, "utf8");
    const references =
      extension === ".md"
        ? markdownReferences(source)
        : projectReferences(source);
    for (const reference of references) {
      let target = reference.target;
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
        target = target.split(/[?#]/)[0]!;
        try {
          target = decodeURIComponent(target).replace(
            /\\([!"#$%&'()*+,\-./:;<=>?@[\]^_`{|}~\\])/g,
            "$1",
          );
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
  return { markdownTargets, projectTargets, skippedProjectExpressions, issues };
}
