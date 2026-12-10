#!/usr/bin/env node
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import {
  existsSync,
  lstatSync,
  mkdirSync,
  mkdtempSync,
  readFileSync,
  readdirSync,
  renameSync,
  rmSync,
  type Stats,
  writeFileSync,
} from "node:fs";
import { basename, dirname, join, parse, resolve, sep } from "node:path";
import { parseArgs } from "node:util";

interface Bundle {
  schemaVersion: number;
  name: string;
  version: string;
  source: { revision: string; clean: boolean };
  files: Record<string, string>;
}

const name = "@oxface/modular-monolith-patterns";
const marker = ".gloaming-skill.json";
const source = resolve(import.meta.dirname, "skill");
const hash = (bytes: Uint8Array) =>
  createHash("sha256").update(bytes).digest("hex");

function requireBundle(value: unknown): asserts value is Bundle {
  const bundle = value as Bundle;
  assert(
    bundle && bundle.schemaVersion === 1 && bundle.name === name,
    "Unrecognized managed skill bundle.",
  );
  assert(
    typeof bundle.version === "string" &&
      /^\d+\.\d+\.\d+(?:-[a-z0-9.-]+)?$/.test(bundle.version),
  );
  assert(
    bundle.files &&
      !Array.isArray(bundle.files) &&
      typeof bundle.files === "object",
  );
  const files = Object.entries(bundle.files);
  assert(files.length > 0 && files.length <= 100 && bundle.files["SKILL.md"]);
  for (const [file, digest] of files) {
    assert(
      /^[A-Za-z0-9][A-Za-z0-9-]*\.md$/.test(file),
      "Managed paths must be sibling Markdown files.",
    );
    assert(typeof digest === "string" && /^[a-f0-9]{64}$/.test(digest));
  }
}

function rejectSymlinks(path: string) {
  for (let selected = resolve(path); ; selected = dirname(selected)) {
    const entry = lstatSync(selected, { throwIfNoEntry: false });
    assert(
      !entry?.isSymbolicLink(),
      `Refuse symbolic-link destination: ${selected}`,
    );
    if (dirname(selected) === selected) break;
  }
}

// A destination parent must be a real directory that only the current user or root can change:
// another user who can rename its entries could redirect the folders created beneath it.
// Group write is accepted only for the user's primary group, the per-user private group of
// systems such as Ubuntu; the sticky bit limits renames to each entry's owner.
function requireTrustedParent(path: string, status: Stats) {
  assert(!status.isSymbolicLink(), `Refuse symbolic-link destination: ${path}`);
  assert(
    status.isDirectory(),
    `Refuse destination parent that is not a directory: ${path}`,
  );
  const uid = process.getuid?.();
  if (uid === undefined) return;
  assert(
    status.uid === uid || status.uid === 0,
    `Refuse destination parent owned by another user: ${path}`,
  );
  const shared =
    (status.mode & 0o002) !== 0 ||
    ((status.mode & 0o020) !== 0 && status.gid !== process.getgid?.());
  assert(
    !shared || (status.mode & 0o1000) !== 0,
    `Refuse destination parent writable by other users: ${path}`,
  );
}

// Checks every existing parent from the root down and returns the missing ones in creation order.
function trustedParents(destination: string) {
  const { root } = parse(destination);
  const missing: string[] = [];
  let current = root;
  for (const part of [
    "",
    ...dirname(destination).slice(root.length).split(sep),
  ]) {
    current = join(current, part);
    const status = missing.length
      ? undefined
      : lstatSync(current, { throwIfNoEntry: false });
    if (status) requireTrustedParent(current, status);
    else missing.push(current);
  }
  return missing;
}

function readFiles(directory: string, bundle: Bundle) {
  const files = new Map<string, Buffer>();
  for (const [file, digest] of Object.entries(bundle.files)) {
    const path = join(directory, file);
    const entry = lstatSync(path);
    assert(
      entry.isFile() && !entry.isSymbolicLink(),
      `Refuse non-file skill input: ${file}`,
    );
    const bytes = readFileSync(path);
    assert.equal(
      hash(bytes),
      digest,
      `Skill file differs from managed content: ${file}`,
    );
    files.set(file, bytes);
  }
  return files;
}

function install(target: string, dryRun: boolean, update: boolean) {
  const bundle: unknown = JSON.parse(
    readFileSync(join(source, "bundle.json"), "utf8"),
  );
  requireBundle(bundle);
  const files = readFiles(source, bundle);
  const destination = resolve(target);
  // A dry run reports the same refusal; nothing is created until the parents are trusted.
  trustedParents(destination);
  rejectSymlinks(destination);
  let existing: Bundle | undefined;
  if (existsSync(destination)) {
    assert(
      lstatSync(destination).isDirectory(),
      "The destination must be a skill directory.",
    );
    const manifest = join(destination, marker);
    assert(
      existsSync(manifest) && !lstatSync(manifest).isSymbolicLink(),
      "Refuse to replace an unmanaged skill directory.",
    );
    const managed: unknown = JSON.parse(readFileSync(manifest, "utf8"));
    requireBundle(managed);
    readFiles(destination, managed);
    assert.deepEqual(
      readdirSync(destination).sort(),
      [...Object.keys(managed.files), marker].sort(),
      "Preserve additional user files; choose another destination.",
    );
    if (
      JSON.stringify(managed.files) === JSON.stringify(bundle.files) &&
      managed.version === bundle.version
    ) {
      console.log(
        `Already installed ${name}@${bundle.version}: ${destination}`,
      );
      return;
    }
    assert(
      update,
      "A different managed version exists. Use --update after reviewing the change.",
    );
    existing = managed;
  }
  console.log(
    `${dryRun ? "Would install" : "Installing"} ${name}@${bundle.version}: ${destination}`,
  );
  if (dryRun) return;

  // Create one level at a time inside trusted parents, checking each new folder before the next.
  // New folders never grant group or world write, whatever the umask or primary group.
  for (const directory of trustedParents(destination)) {
    mkdirSync(directory, { mode: 0o755 });
    requireTrustedParent(directory, lstatSync(directory));
  }
  rejectSymlinks(destination);
  const temporary = mkdtempSync(
    join(dirname(destination), `.${basename(destination)}-`),
  );
  const previous = join(temporary, "previous");
  let moved = false;
  let installed = false;
  try {
    const staged = join(temporary, "skill");
    mkdirSync(staged);
    for (const [file, bytes] of files)
      writeFileSync(join(staged, file), bytes, { flag: "wx" });
    writeFileSync(
      join(staged, marker),
      JSON.stringify(bundle, null, 2) + "\n",
      { flag: "wx" },
    );
    if (existing) {
      rejectSymlinks(destination);
      readFiles(destination, existing);
      assert.deepEqual(
        readdirSync(destination).sort(),
        [...Object.keys(existing.files), marker].sort(),
        "The installed skill changed during preparation.",
      );
      renameSync(destination, previous);
      moved = true;
    } else
      assert(
        !existsSync(destination),
        "The destination appeared during preparation; preserve it.",
      );
    renameSync(staged, destination);
    installed = true;
  } catch (error) {
    if (moved && !existsSync(destination)) {
      renameSync(previous, destination);
      moved = false;
    }
    throw error;
  } finally {
    // Preserve the recovery copy if restoring an interrupted update itself failed.
    if (installed || !moved)
      rmSync(temporary, { recursive: true, force: true });
  }
  console.log(
    `Installed ${files.size} documents. Reload the agent's skill discovery if needed.`,
  );
}

try {
  const { values, positionals } = parseArgs({
    options: {
      target: { type: "string" },
      "dry-run": { type: "boolean" },
      update: { type: "boolean" },
      version: { type: "boolean" },
      help: { type: "boolean" },
    },
    allowPositionals: true,
  });
  if (values.version) {
    const bundle = JSON.parse(
      readFileSync(join(source, "bundle.json"), "utf8"),
    ) as unknown;
    requireBundle(bundle);
    console.log(`${name}@${bundle.version}`);
  } else if (values.help || positionals.length === 0) {
    console.log(
      "Usage: modular-monolith-patterns install [--target PATH] [--dry-run] [--update]\nDefault: .agents/skills/modular-monolith-patterns in the current project. Existing edits are preserved.",
    );
  } else {
    assert.deepEqual(positionals, ["install"], "Choose the install command.");
    install(
      values.target ?? ".agents/skills/modular-monolith-patterns",
      values["dry-run"] ?? false,
      values.update ?? false,
    );
  }
} catch (error) {
  console.error(
    error instanceof Error ? error.message : "Skill installation failed.",
  );
  process.exitCode = 1;
}
