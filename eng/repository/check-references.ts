import { execFileSync } from "node:child_process";
import { checkRepository } from "./references.ts";

// File names, targets and error messages come from contributors. Escape control, format
// and separator characters so each diagnostic stays one line. A GitHub Actions runner
// reads a line as a workflow command when it starts with `::` after leading whitespace,
// or when it contains `##[` anywhere, so escape a leading whitespace character or colon
// and the second `#` of each `##[`.
function report(line: string) {
  const escape = (char: string) => `\\u{${char.codePointAt(0)!.toString(16)}}`;
  console.error(
    line
      .replace(/[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]/gu, escape)
      .replace(/^[\s:]/u, escape)
      .replace(/##\[/g, "#\\u{23}["),
  );
}

try {
  const root = execFileSync("git", ["rev-parse", "--show-toplevel"], {
    encoding: "utf8",
  }).trim();
  const result = checkRepository(root);
  for (const warning of result.gitWarnings) report(`git ls-files: ${warning}`);
  for (const issue of result.issues) {
    report(
      "line" in issue
        ? `${issue.file}:${issue.line}: ${issue.target}: ${issue.reason}`
        : `${issue.file}: ${issue.reason}`,
    );
  }
  console.log(
    `Checked ${result.markdownTargets} local Markdown targets and ${result.projectTargets} literal project/source targets; ` +
      `skipped ${result.skippedProjectExpressions} MSBuild expressions/globs. ${result.issues.length} broken references.` +
      (result.gitWarnings.length
        ? ` Git wrote ${result.gitWarnings.length} lines to standard error.`
        : ""),
  );
  if (result.issues.length || result.gitWarnings.length) process.exitCode = 1;
} catch (error) {
  report(error instanceof Error ? error.message : String(error));
  process.exitCode = 1;
}
