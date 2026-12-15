import { execFileSync } from "node:child_process";
import { existsSync, readFileSync } from "node:fs";
import { posix, resolve } from "node:path";
import { fromMarkdown } from "mdast-util-from-markdown";

export type ReferenceIssue = {
  file: string;
  line: number;
  target: string;
  reason: string;
};

type Node = {
  type: string;
  url?: string;
  position?: { start: { line: number } };
  children?: Node[];
};

// The destination of each link, image and reference definition in a CommonMark document.
// HTML, such as a comment around a link, and code are not links.
function* links(node: Node): Generator<{ target: string; line: number }> {
  if (node.url !== undefined)
    yield { target: node.url, line: node.position?.start.line ?? 0 };
  for (const child of node.children ?? []) yield* links(child);
}

// Checks that every local Markdown link resolves to a Git-tracked or non-ignored path in
// the repository. External URLs and fragment-only links are not checked.
export function checkRepository(root: string) {
  const listing = execFileSync(
    "git",
    ["ls-files", "--cached", "--others", "--exclude-standard", "-z"],
    { cwd: root, encoding: "utf8", maxBuffer: 64 << 20 },
  );
  // Deleted files that are still in the index are absent targets.
  const owned = new Set(
    listing.split("\0").filter((p) => p && existsSync(resolve(root, p))),
  );
  const directories = new Set<string>();
  for (const path of owned)
    for (let dir = posix.dirname(path); dir !== "."; dir = posix.dirname(dir))
      directories.add(dir);

  const issues: ReferenceIssue[] = [];
  let checked = 0;
  for (const file of [...owned].filter((p) => /\.md$/i.test(p)).sort()) {
    const tree = fromMarkdown(readFileSync(resolve(root, file), "utf8"));
    for (const { target, line } of links(tree as Node)) {
      if (/^(?:[a-z][a-z0-9+.-]*:|\/\/|#)/i.test(target)) continue;
      const report = (reason: string) =>
        issues.push({ file, line, target, reason });
      let path: string;
      try {
        path = decodeURIComponent(target.split(/[?#]/)[0]!);
      } catch {
        report("invalid URI encoding");
        continue;
      }
      checked++;
      const resolved = posix.join(posix.dirname(file), path).replace(/\/$/, "");
      if (path.startsWith("/") || /^\.\.(?:\/|$)/.test(resolved))
        report("target must be relative and inside the repository");
      else if (
        resolved !== "." &&
        !owned.has(resolved) &&
        !directories.has(resolved)
      )
        report(
          existsSync(resolve(root, resolved))
            ? "target is ignored by Git"
            : "target does not exist",
        );
    }
  }
  return { checked, issues };
}
