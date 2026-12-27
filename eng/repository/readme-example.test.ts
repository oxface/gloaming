import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import test from "node:test";

const root = resolve(import.meta.dirname, "../..");
const program = "src/Gloaming.Messaging/samples/FirstOutbox/Program.cs";

// The build compiles the program, so an example that equals its region compiles too.
test("the only C# block of the root README is the region of the FirstOutbox sample", () => {
  const read = (path: string) =>
    readFileSync(resolve(root, path), "utf8").replaceAll("\r\n", "\n");
  const readme = read("README.md");
  const [, region] =
    /^#region README example\n([^]*?)^#endregion$/m.exec(read(program)) ?? [];
  const blocks = readme.match(
    /^[ \t]*(`{3,}|~{3,})[ \t]*(csharp|cs|c#)(?!\S)/gim,
  );
  const holds =
    blocks?.length === 1 && readme.includes(`\`\`\`csharp\n${region}\`\`\`\n`);
  assert(
    region && holds,
    `README.md must have one C# block, tagged csharp and equal to the region "README example" of ${program}.`,
  );
});
