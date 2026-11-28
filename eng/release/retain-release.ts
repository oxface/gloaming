import { fileURLToPath } from "node:url";
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import { basename, join, resolve } from "node:path";
import { parseArgs } from "node:util";
import { archiveHash, verifiedPublication } from "./release-set.ts";

const { values } = parseArgs({
  options: {
    manifest: { type: "string" },
    verification: { type: "string" },
    hosted: { type: "string" },
  },
  allowPositionals: false,
});
assert(
  values.manifest && values.verification,
  "Usage: retain-release.ts --manifest FILE --verification FILE [--hosted FILE]",
);
const selected = verifiedPublication(
  resolve(values.manifest),
  resolve(values.verification),
);
const token = process.env.GITHUB_TOKEN;
const repository = process.env.GITHUB_REPOSITORY;
assert(
  token && repository === "oxface/gloaming",
  "Retain releases using the canonical repository publishing workflow.",
);
assert.equal(
  process.env.GITHUB_SHA,
  selected.source.revision,
  "Retain artifacts from the verified source tag.",
);
const apiRoot = `https://api.github.com/repos/${repository}`;
async function request(url: string, init: RequestInit = {}) {
  const response = await fetch(url, {
    ...init,
    headers: {
      Authorization: `Bearer ${token}`,
      Accept: "application/vnd.github+json",
      "X-GitHub-Api-Version": "2022-11-28",
      ...init.headers,
    },
    signal: AbortSignal.timeout(120_000),
  });
  assert(
    response.ok || response.status === 404,
    `GitHub release request failed (${response.status}).`,
  );
  return response;
}
interface Release {
  id: number;
  draft: boolean;
  tag_name: string;
  target_commitish: string;
  upload_url: string;
}
const tag = `gloaming-v${selected.version}`;
const found = await request(`${apiRoot}/releases/tags/${tag}`);
let release: Release;
if (found.status === 404) {
  assert(
    !values.hosted,
    "Retain verified upload archives before completing a release.",
  );
  const created = await request(`${apiRoot}/releases`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({
      tag_name: tag,
      target_commitish: selected.source.revision,
      name: `Gloaming ${selected.version}`,
      draft: true,
      prerelease: selected.version.includes("-"),
      body: `Source: ${selected.repository}/commit/${selected.source.revision}\n\n${readFileSync(new URL("./changes.md", import.meta.url), "utf8")}\n\nThe package manifest and verification receipt identify this exact release. Hosted acceptance is attached before the draft is published.`,
    }),
  });
  assert(created.ok);
  release = (await created.json()) as Release;
} else release = (await found.json()) as Release;
assert.equal(release.tag_name, tag);
assert.equal(release.target_commitish, selected.source.revision);
const list = await request(
  `${apiRoot}/releases/${release.id}/assets?per_page=100`,
);
assert(list.ok);
const assets = (await list.json()) as {
  id: number;
  name: string;
  digest?: string;
}[];
const files: [string, string][] = [
  ...selected.archives,
  ...selected.symbols,
].map((entry) => [join(selected.feed, entry.file), entry.file]);
files.push(
  [resolve(values.manifest), basename(values.manifest)],
  [resolve(values.verification), `verification.${selected.version}.json`],
  [fileURLToPath(new URL("./changes.md", import.meta.url)), "changes.md"],
);
if (values.hosted) {
  const hosted = JSON.parse(readFileSync(resolve(values.hosted), "utf8")) as {
    version: string;
    source: { revision: string };
    restores: unknown[];
    packages: { contentsMatch: boolean }[];
  };
  assert.equal(hosted.version, selected.version);
  assert.equal(hosted.source.revision, selected.source.revision);
  assert.equal(hosted.restores.length, 2);
  assert.equal(hosted.packages.length, 16);
  assert(hosted.packages.every((item) => item.contentsMatch));
  const directory = resolve(values.hosted, "..");
  for (const file of [
    "hosted-verification.json",
    "Consumer.csproj",
    "Program.cs",
    "ReviewedAgentJourney.cs",
    "NuGet.Config",
    "global.json",
    "Directory.Build.props",
    "Directory.Build.targets",
    "Directory.Packages.props",
    "packages.lock.json",
  ])
    files.push([join(directory, file), file]);
}
for (const [file, name] of files) {
  const existing = assets.find((asset) => asset.name === name);
  if (existing) {
    const expected = archiveHash(file);
    if (existing.digest)
      assert.equal(
        existing.digest,
        `sha256:${expected}`,
        `Never overwrite retained asset ${name}.`,
      );
    else {
      const downloaded = await request(
        `${apiRoot}/releases/assets/${existing.id}`,
        { headers: { Accept: "application/octet-stream" } },
      );
      assert(downloaded.ok);
      assert.equal(
        createHash("sha256")
          .update(new Uint8Array(await downloaded.arrayBuffer()))
          .digest("hex"),
        expected,
        `Never overwrite retained asset ${name}.`,
      );
    }
    continue;
  }
  assert(
    release.draft,
    "Do not append unreviewed assets to a completed release.",
  );
  const uploaded = await request(
    `${release.upload_url.split("{")[0]}?name=${encodeURIComponent(name)}`,
    {
      method: "POST",
      headers: { "Content-Type": "application/octet-stream" },
      body: readFileSync(file),
    },
  );
  assert(uploaded.ok, `Failed to retain ${name}.`);
}
if (values.hosted && release.draft) {
  const completed = await request(`${apiRoot}/releases/${release.id}`, {
    method: "PATCH",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ draft: false }),
  });
  assert(completed.ok);
}
console.log(
  `Retained immutable release assets: ${selected.repository}/releases/tag/${tag}`,
);
