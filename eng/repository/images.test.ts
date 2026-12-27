import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { readFileSync } from "node:fs";
import { join, resolve } from "node:path";
import test from "node:test";

const root = resolve(import.meta.dirname, "../..");

// One rule for every container image that a test or a repository command starts: a readable tag
// plus the image index digest, so the runtime pulls the same image even if the tag moves, and one
// reference per image name.
test("tests and repository commands pin every container image to a digest", () => {
  const pinned = /^[^\s@]+:[^\s@]+@sha256:[0-9a-f]{64}$/;
  const references: { where: string; reference: string }[] = [];
  const files = (pattern: string) =>
    execFileSync("git", ["ls-files", "-z", pattern], {
      cwd: root,
      encoding: "utf8",
    })
      .split("\0")
      .filter(Boolean);

  // The containers of the repository commands (eng/repository/compose.yaml).
  for (const file of files("*compose*.y*ml"))
    for (const [, reference] of readFileSync(join(root, file), "utf8").matchAll(
      /^\s*image:\s*(.*?)\s*$/gm,
    ))
      references.push({ where: `${file} image`, reference: reference! });

  // Testcontainers module builders take the image as their first argument. A generic
  // ContainerBuilder takes it there too, or names it with WithImage after an empty argument list.
  // The Wholesale AppHosts name their images with WithPinnedImage. Arguments must be literals, so
  // that this check can read them.
  const violations: string[] = [];
  for (const file of files("*.cs")) {
    const text = readFileSync(join(root, file), "utf8");
    const calls = [...text.matchAll(/^using Testcontainers\.(\w+);/gm)].map(
      ([, module]) => [`new ${module}Builder`, `new\\s+${module}Builder`],
    );
    calls.push(
      ["new ContainerBuilder", "new\\s+ContainerBuilder(?!\\s*\\(\\s*\\))"],
      ["WithImage", "\\.With(?:Pinned)?Image"],
    );
    for (const [call, pattern] of calls)
      for (const [, literal] of text.matchAll(
        new RegExp(`${pattern}\\s*\\(\\s*(?:"([^"]*)")?`, "g"),
      ))
        if (literal === undefined)
          violations.push(`${file} ${call}: no literal image reference`);
        else references.push({ where: `${file} ${call}`, reference: literal });
  }

  const versions = new Map<string, Set<string>>();
  for (const { where, reference } of references) {
    if (!pinned.test(reference)) violations.push(`${where}: ${reference}`);
    const name = reference.split(/[:@]/)[0]!;
    versions.set(name, (versions.get(name) ?? new Set()).add(reference));
  }
  for (const [name, set] of versions)
    if (set.size > 1)
      violations.push(
        `${name} has ${set.size} references: ${[...set].join(", ")}`,
      );
  for (const source of [".cs ", ".yaml "])
    assert(references.some(({ where }) => where.includes(source)));
  assert.deepEqual(violations, []);
});
