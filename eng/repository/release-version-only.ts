import { execFileSync } from "node:child_process";
import { isDeepStrictEqual } from "node:util";

const props = "src/Directory.Build.props";
const skill = "modular-monolith-patterns";
const changelogs = new Set(["CHANGELOG.md", `${skill}/CHANGELOG.md`]);
const version = /^(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)(?:-[\w.-]+)?$/;
const marker =
  /(^[\t ]*<!-- x-release-please-start-version -->\r?\n[\t ]*<VersionPrefix>)([^<>\r\n]+)(<\/VersionPrefix>\r?\n[\t ]*<!-- x-release-please-end -->\r?$)/gm;

function git(...args: string[]): string {
  return execFileSync("git", args, {
    encoding: "utf8",
    stdio: ["ignore", "pipe", "pipe"],
  });
}

function maskProps(source: string): string {
  const matches = [...source.matchAll(marker)];
  const value = matches[0]?.[2];
  if (matches.length !== 1 || !value || !version.test(value))
    throw new Error("Invalid marked VersionPrefix");
  return source.replace(marker, "$1#$3");
}

function maskJson(source: string, fields: string[][]): unknown {
  const data = JSON.parse(source) as Record<string, unknown>;
  for (const [...path] of fields) {
    const key = path.pop()!;
    let container = data;
    for (const segment of path)
      container = container[segment] as Record<string, unknown>;
    const value = container[key];
    if (typeof value !== "string" || !version.test(value))
      throw new Error("Invalid release metadata version");
    container[key] = null;
  }
  return data;
}

function isVersionOnly(base: string, head: string): boolean {
  const sha = /^[0-9a-f]{40}$/;
  if (!sha.test(base) || !sha.test(head) || base === head) return false;
  git("merge-base", "--is-ancestor", base, head);
  const entries = git("diff", "--raw", "--no-renames", "-z", base, head, "--")
    .split("\0")
    .slice(0, -1);
  const allowedFields: Record<string, string[][]> = {
    ".release-please-manifest.json": [["."], [skill]],
    [`${skill}/package.json`]: [["version"]],
    [`${skill}/package-lock.json`]: [["version"], ["packages", "", "version"]],
  };
  let nugetVersionChanged = false;
  for (let i = 0; i < entries.length; i += 2) {
    const header = entries[i]!;
    const path = entries[i + 1]!;
    if (!/^:100644 100644 [0-9a-f]+ [0-9a-f]+ M$/.test(header)) return false;
    if (changelogs.has(path)) continue;
    if (path !== props && !Object.hasOwn(allowedFields, path)) return false;
    const before = git("show", `${base}:${path}`);
    const after = git("show", `${head}:${path}`);
    if (path === props) {
      if (maskProps(before) !== maskProps(after)) return false;
      nugetVersionChanged = before !== after;
    } else if (
      !isDeepStrictEqual(
        maskJson(before, allowedFields[path]!),
        maskJson(after, allowedFields[path]!),
      )
    ) {
      return false;
    }
  }
  return nugetVersionChanged;
}

try {
  console.log(isVersionOnly(process.argv[2] ?? "", process.argv[3] ?? ""));
} catch {
  // No proof of a version-only range: leave normal CI selection in effect.
  console.log(false);
}
