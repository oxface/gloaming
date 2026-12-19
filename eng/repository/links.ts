// Checks the local links of the repository's Markdown with lychee: `node eng/repository/links.ts`,
// part of `npm run check`. It checks each Markdown file that Git tracks or does not ignore, as the
// working tree holds it; lychee.toml at the root holds the settings. lychee runs from its image,
// so the check needs Docker and no other installation.
import { execFileSync, spawnSync } from "node:child_process";
import { existsSync } from "node:fs";
import { resolve } from "node:path";
import { lychee } from "./images.ts";

const root = resolve(import.meta.dirname, "../..");
const files = execFileSync(
  "git",
  ["ls-files", "-z", "--cached", "--others", "--exclude-standard", "*.md"],
  { cwd: root, encoding: "utf8", maxBuffer: 16 * 1024 * 1024 },
)
  .split("\0")
  .filter((file) => file !== "" && existsSync(resolve(root, file)));

const result = spawnSync(
  "docker",
  [
    "run",
    "--rm",
    "--network=none",
    `--volume=${root}:/repository:ro`,
    "--workdir=/repository",
    lychee,
    "--config=lychee.toml",
    "--",
    ...files,
  ],
  { stdio: "inherit" },
);
if (result.error) throw result.error;
process.exit(result.status ?? 1);
