import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { readFileSync } from "node:fs";
import { join, resolve } from "node:path";
import test from "node:test";
import * as images from "./images.ts";

const root = resolve(import.meta.dirname, "../..");

// One rule for every container image that a test or a repository command starts: a readable tag
// plus the image index digest, so the runtime pulls the same image even if the tag moves, and one
// reference per image name.
test("tests and repository commands pin every container image to a digest", () => {
  const pinned = /^[^\s@]+:[^\s@]+@sha256:[0-9a-f]{64}$/;
  const references = Object.entries(images).map(([name, reference]) => ({
    where: `eng/repository/images.ts ${name}`,
    reference,
  }));

  // Testcontainers module builders take the image as their first argument. A generic
  // ContainerBuilder takes it there too, or names it with WithImage after an empty argument list.
  // An Aspire resource's tag must be followed by its digest. Arguments must be literals, so that
  // this check can read them.
  const violations: string[] = [];
  const sources = execFileSync("git", ["ls-files", "-z", "*.cs"], {
    cwd: root,
    encoding: "utf8",
  });
  for (const file of sources.split("\0").filter(Boolean)) {
    const text = readFileSync(join(root, file), "utf8");
    const calls = [...text.matchAll(/^using Testcontainers\.(\w+);/gm)].map(
      ([, module]) => [`new ${module}Builder`, `new\\s+${module}Builder`],
    );
    calls.push(
      ["new ContainerBuilder", "new\\s+ContainerBuilder(?!\\s*\\(\\s*\\))"],
      ["WithImage", "\\.WithImage"],
    );
    for (const [call, pattern] of calls)
      for (const [, literal] of text.matchAll(
        new RegExp(`${pattern}\\s*\\(\\s*(?:"([^"]*)")?`, "g"),
      ))
        if (literal === undefined)
          violations.push(`${file} ${call}: no literal image reference`);
        else references.push({ where: `${file} ${call}`, reference: literal });
    for (const [, tag, digest] of text.matchAll(
      /\.WithImageTag\(\s*(?:"([^"]*)"\s*\))?(?:\s*\.WithImageSHA256\(\s*"([^"]*)"\s*\))?/g,
    ))
      if (tag === undefined || !/^[0-9a-f]{64}$/.test(digest ?? ""))
        violations.push(
          `${file} WithImageTag("${tag}"): no literal tag followed by WithImageSHA256`,
        );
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
  assert(references.some(({ where }) => where.includes(".cs ")));
  assert.deepEqual(violations, []);
});
