import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import {
  mkdirSync,
  mkdtempSync,
  readdirSync,
  readFileSync,
  rmSync,
  writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import test from "node:test";
import { crc32, deflateRawSync } from "node:zlib";
import { load } from "js-yaml";

const workflows = new URL("../../.github/workflows/", import.meta.url);

type Step = { id?: string; uses?: string; run?: string };
type Container = string | { image?: string };
type Job = {
  needs?: string | string[];
  if?: string;
  uses?: string;
  permissions?: Record<string, string>;
  container?: Container;
  services?: Record<string, Container>;
  steps?: Step[];
};
type Workflow = { jobs: Record<string, Job> };

const read = (file: string) =>
  load(readFileSync(new URL(file, workflows), "utf8")) as Workflow;
const release = read("release.yml");

function bash(
  script: string,
  env: Record<string, string>,
  scratch: string,
): { status: number | null; stdout: string; stderr: string; output: string } {
  const output = join(scratch, "output");
  const summary = join(scratch, "summary");
  writeFileSync(output, "");
  writeFileSync(summary, "");
  const result = spawnSync("bash", ["-e", "-c", script], {
    env: {
      PATH: process.env.PATH,
      GITHUB_REPOSITORY: "oxface/gloaming",
      GITHUB_OUTPUT: output,
      GITHUB_STEP_SUMMARY: summary,
      ...env,
    },
    encoding: "utf8",
  });
  return {
    status: result.status,
    stdout: result.stdout,
    stderr: result.stderr,
    output: readFileSync(output, "utf8"),
  };
}

test("every workflow pins third-party actions to a full commit SHA", () => {
  const files = readdirSync(workflows).filter((file) => file.endsWith(".yml"));
  assert(files.includes("release.yml"));
  for (const file of files)
    for (const [id, job] of Object.entries(read(file).jobs)) {
      const uses = [job.uses, ...(job.steps ?? []).map((s) => s.uses)];
      for (const action of uses)
        if (action && !action.startsWith("./"))
          assert.match(action, /@[0-9a-f]{40}$/, `${file} ${id}: ${action}`);
    }
});

test("every workflow pins job and service container images to a digest", () => {
  const image = (container: Container) =>
    typeof container === "string" ? container : container.image;
  const files = readdirSync(workflows).filter((file) => file.endsWith(".yml"));
  for (const file of files)
    for (const [id, job] of Object.entries(read(file).jobs)) {
      const containers = [job.container, ...Object.values(job.services ?? {})];
      for (const container of containers) {
        const reference = container && image(container);
        if (reference)
          assert.match(
            reference,
            /^[^\s@]+:[^\s@]+@sha256:[0-9a-f]{64}$/,
            `${file} ${id}: ${reference}`,
          );
      }
    }
});

test("release selection accepts only created or requested tags on main", (context) => {
  const select = release.jobs.select!;
  assert.equal(select.needs, "release-please");
  assert.deepEqual(select.permissions, { contents: "read" });
  assert.match(select.if ?? "", /!cancelled\(\)/);
  assert.match(select.if ?? "", /needs\.release-please\.result == 'skipped'/);
  const script = select.steps?.find((s) => s.id === "select")?.run;
  assert(script);
  const scratch = mkdtempSync(join(tmpdir(), "release-selection-"));
  context.after(() => rmSync(scratch, { recursive: true, force: true }));
  const sha = "a".repeat(40);
  const gh = `gh() {
  [[ "$1" == api ]] || return 99
  case "$2" in
    repos/oxface/gloaming/git/ref/tags/*) printf '%s\\n' "$TAG_SHA" ;;
    "repos/oxface/gloaming/compare/main...$TAG_SHA") printf '%s\\n' "$COMPARE" ;;
    *) return 98 ;;
  esac
}
`;
  const run = (env: Record<string, string>) =>
    bash(
      gh + script,
      {
        GITHUB_EVENT_NAME: "push",
        REQUESTED_TAG: "",
        NUGET_CREATED_TAG: "",
        NPM_CREATED_TAG: "",
        TAG_SHA: sha,
        COMPARE: "identical",
        ...env,
      },
      scratch,
    );

  const quiet = run({});
  assert.equal(quiet.status, 0, quiet.stderr);
  assert.equal(quiet.output, "");

  const grouped = run({
    NUGET_CREATED_TAG: "gloaming-v0.1.3",
    NPM_CREATED_TAG: "modular-monolith-patterns-v0.2.0",
  });
  assert.equal(grouped.status, 0, grouped.stderr);
  assert.equal(
    grouped.output,
    `nuget_tag=gloaming-v0.1.3\nnuget_version=0.1.3\nnuget_sha=${sha}\n` +
      `npm_tag=modular-monolith-patterns-v0.2.0\nnpm_version=0.2.0\nnpm_sha=${sha}\n`,
  );

  const recovery = run({
    GITHUB_EVENT_NAME: "workflow_dispatch",
    REQUESTED_TAG: "modular-monolith-patterns-v0.2.0",
    NUGET_CREATED_TAG: "gloaming-v9.9.9",
    COMPARE: "behind",
  });
  assert.equal(recovery.status, 0, recovery.stderr);
  assert.equal(
    recovery.output,
    `npm_tag=modular-monolith-patterns-v0.2.0\nnpm_version=0.2.0\nnpm_sha=${sha}\n`,
  );

  for (const [env, message] of [
    [
      { GITHUB_EVENT_NAME: "workflow_dispatch", REQUESTED_TAG: "v0.1.3" },
      "is not a Gloaming release tag",
    ],
    [
      {
        GITHUB_EVENT_NAME: "workflow_dispatch",
        REQUESTED_TAG: "gloaming-v0.1.3-rc.1",
      },
      "does not name a stable version",
    ],
    [
      {
        NUGET_CREATED_TAG: "gloaming-v0.1.3",
        TAG_SHA: "",
      },
      "is not a lightweight tag of a commit",
    ],
    [
      {
        NUGET_CREATED_TAG: "gloaming-v0.1.3",
        COMPARE: "diverged",
      },
      "does not point to a commit on main",
    ],
  ] as const) {
    const rejected = run(env);
    assert.equal(rejected.status, 1, rejected.stderr);
    assert.match(rejected.stdout, new RegExp(message));
    assert.equal(rejected.output, "");
  }
});

// Each `run` step of a job runs in order, as on a runner, until the first one fails.
function runJob(
  job: Job,
  stubs: string,
  env: Record<string, string>,
  scratch: string,
) {
  const scripts = (job.steps ?? []).flatMap((step) =>
    step.run ? [step.run] : [],
  );
  assert(scripts.length > 0);
  let status: number | null = 0;
  let stdout = "";
  let stderr = "";
  for (const script of scripts) {
    const result = bash(stubs + script, env, scratch);
    status = result.status;
    stdout += result.stdout;
    stderr += result.stderr;
    if (status !== 0) break;
  }
  return { status, stdout, stderr };
}

type Entry = readonly [name: string, content: string];

// A minimal ZIP writer, so package fixtures need no archiver dependency.
function zip(entries: readonly Entry[], compress = true): Buffer {
  const local: Buffer[] = [];
  const central: Buffer[] = [];
  let offset = 0;
  for (const [name, content] of entries) {
    const data = Buffer.from(content);
    const path = Buffer.from(name);
    const body = compress ? deflateRawSync(data) : data;
    const header = Buffer.alloc(30);
    header.writeUInt32LE(0x04034b50, 0);
    header.writeUInt16LE(20, 4);
    header.writeUInt16LE(compress ? 8 : 0, 8);
    header.writeUInt16LE(0x21, 12);
    header.writeUInt32LE(crc32(data), 14);
    header.writeUInt32LE(body.length, 18);
    header.writeUInt32LE(data.length, 22);
    header.writeUInt16LE(path.length, 26);
    const record = Buffer.alloc(46);
    record.writeUInt32LE(0x02014b50, 0);
    record.writeUInt16LE(20, 4);
    record.writeUInt16LE(20, 6);
    record.writeUInt16LE(compress ? 8 : 0, 10);
    record.writeUInt16LE(0x21, 14);
    record.writeUInt32LE(crc32(data), 16);
    record.writeUInt32LE(body.length, 20);
    record.writeUInt32LE(data.length, 24);
    record.writeUInt16LE(path.length, 28);
    record.writeUInt32LE(offset, 42);
    local.push(header, path, body);
    central.push(record, path);
    offset += header.length + path.length + body.length;
  }
  const directory = Buffer.concat(central);
  const end = Buffer.alloc(22);
  end.writeUInt32LE(0x06054b50, 0);
  end.writeUInt16LE(entries.length, 8);
  end.writeUInt16LE(entries.length, 10);
  end.writeUInt32LE(directory.length, 12);
  end.writeUInt32LE(offset, 16);
  return Buffer.concat([...local, directory, end]);
}

// The registry stubs serve `$REGISTRY/<host>/<path>` for `https://<host>/<path>`. A sibling
// `.status` file overrides the HTTP status; `offline` makes the request itself fail.
const registryStubs = `curl() {
  local output='' url='' code=200
  while (( $# )); do
    case "$1" in
      --output) output=$2; shift 2 ;;
      --header|--write-out|--retry|--max-filesize|--max-time|--proto|--proto-redir) shift 2 ;;
      -*) shift ;;
      *) url=$1; shift ;;
    esac
  done
  printf 'curl %s\\n' "$url" >> "$STUB_LOG"
  local path="$REGISTRY/\${url#https://}"
  if [[ -f "$path.status" ]]; then code=$(<"$path.status"); elif [[ ! -f "$path" ]]; then code=404; fi
  if [[ "$code" == offline ]]; then printf 'curl: (6) Could not resolve host\\n' >&2; return 6; fi
  if [[ "$code" == 200 ]]; then cp "$path" "$output"; else printf 'error page\\n' > "$output"; fi
  printf '%s' "$code"
}
npm_serves() {
  [[ -f "$1" ]] && node -e '
    try {
      const { versions } = JSON.parse(require("fs").readFileSync(process.argv[1], "utf8"));
      process.exit(Object.hasOwn(versions ?? {}, process.argv[2]) ? 0 : 1);
    } catch { process.exit(1); }' "$1" "$2"
}
npm() {
  printf 'npm %s\\n' "$*" >> "$STUB_LOG"
  local metadata="$REGISTRY/registry.npmjs.org/@oxface%2fmodular-monolith-patterns" code=200
  [[ ! -f "$metadata.status" ]] || code=$(<"$metadata.status")
  case "$1" in
    view)
      if [[ "$code" == 200 ]] && npm_serves "$metadata" "\${2##*@}"; then printf '%s\\n' "\${2##*@}"; else return 1; fi ;;
    publish)
      if npm_serves "$metadata" "$STUB_VERSION"; then printf 'npm error code E403\\n' >&2; return 1; fi ;;
    *) return 97 ;;
  esac
}
dotnet() {
  printf 'dotnet %s\\n' "$*" >> "$STUB_LOG"
  [[ "$1 $2" == "nuget push" ]] || return 97
  local file name
  [[ " $* " == *" --skip-duplicate "* ]] && return 0
  for file in $3; do
    name=\${file##*/}
    name=\${name%.nupkg}
    name=\${name,,}
    if [[ -f "$REGISTRY/api.nuget.org/v3-flatcontainer/\${name%."$STUB_VERSION"}/$STUB_VERSION/$name.nupkg" ]]; then
      printf 'error: Response status code does not indicate success: 409 (Conflict).\\n' >&2
      return 1
    fi
  done
}
`;

function registryScenario(scratch: string) {
  const registry = join(scratch, "registry");
  const runner = join(scratch, "runner");
  const log = join(scratch, "calls");
  mkdirSync(join(runner, "packages"), { recursive: true });
  writeFileSync(log, "");
  return {
    runner,
    packages: join(runner, "packages"),
    env: { REGISTRY: registry, RUNNER_TEMP: runner, STUB_LOG: log },
    serve(url: string, body?: Buffer | string, status?: string) {
      const path = join(registry, url.replace(/^https:\/\//, ""));
      mkdirSync(dirname(path), { recursive: true });
      if (body !== undefined) writeFileSync(path, body);
      if (status !== undefined) writeFileSync(`${path}.status`, status);
    },
    calls: (prefix: string) =>
      readFileSync(log, "utf8")
        .split("\n")
        .filter((line) => line.startsWith(prefix)),
  };
}

test("NuGet publication proves each package the registry already serves is identical", async (t) => {
  const job = release.jobs["publish-nuget"]!;
  const steps = job.steps ?? [];
  const login = steps.findIndex((step) =>
    step.uses?.startsWith("NuGet/login@"),
  );
  const reads = steps.findIndex((step) =>
    step.run?.includes("v3-flatcontainer"),
  );
  assert(
    reads >= 0 && reads < login,
    "registry content is read before the NuGet login",
  );
  const version = "0.3.0";
  const contents = (id: string): Entry[] => [
    ["[Content_Types].xml", "<Types />"],
    ["_rels/.rels", "<Relationships />"],
    [`${id}.nuspec`, `<package><metadata><id>${id}</id></metadata></package>`],
    [`lib/net10.0/${id}.dll`, `${id} library`],
  ];
  const ids = ["Gloaming.Json", "Gloaming.Messaging"];
  const url = (id: string) =>
    `https://api.nuget.org/v3-flatcontainer/${id.toLowerCase()}/${version}/` +
    `${id.toLowerCase()}.${version}.nupkg`;
  // nuget.org adds a repository signature; the served archive may also differ in entry order
  // and compression without changing any entry's content.
  const served = (entries: Entry[]) =>
    zip(
      [...entries]
        .reverse()
        .concat([[".signature.p7s", "repository signature"]]),
      false,
    );

  const run = (arrange: (s: ReturnType<typeof registryScenario>) => void) => {
    const scratch = mkdtempSync(join(tmpdir(), "release-nuget-"));
    t.after(() => rmSync(scratch, { recursive: true, force: true }));
    const scenario = registryScenario(scratch);
    for (const id of ids) {
      writeFileSync(
        join(scenario.packages, `${id}.${version}.nupkg`),
        zip(contents(id)),
      );
      writeFileSync(
        join(scenario.packages, `${id}.${version}.snupkg`),
        `${id} symbols`,
      );
    }
    arrange(scenario);
    const result = runJob(
      job,
      registryStubs,
      {
        ...scenario.env,
        VERSION: version,
        STUB_VERSION: version,
        NUGET_API_KEY: "key",
      },
      scratch,
    );
    return {
      ...result,
      pushes: scenario.calls("dotnet "),
      packages: scenario.packages,
    };
  };
  const push = (packages: string, id: string, skip: boolean) =>
    `dotnet nuget push ${join(packages, `${id}.${version}.nupkg`)} ` +
    `--source https://api.nuget.org/v3/index.json --api-key key${skip ? " --skip-duplicate" : ""}`;

  await t.test(
    "identical served content pushes each package for its symbols",
    () => {
      const result = run((s) =>
        ids.forEach((id) => s.serve(url(id), served(contents(id)))),
      );
      assert.equal(result.status, 0, result.stdout + result.stderr);
      assert.deepEqual(
        result.pushes,
        ids.map((id) => push(result.packages, id, true)),
      );
    },
  );

  await t.test(
    "a package the registry does not serve is pushed without skipping",
    () => {
      const result = run((s) =>
        s.serve(
          url("Gloaming.Messaging"),
          served(contents("Gloaming.Messaging")),
        ),
      );
      assert.equal(result.status, 0, result.stdout + result.stderr);
      assert.deepEqual(result.pushes, [
        push(result.packages, "Gloaming.Json", false),
        push(result.packages, "Gloaming.Messaging", true),
      ]);
    },
  );

  await t.test(
    "an accepted package that is not yet served fails the push",
    () => {
      const result = run((s) => {
        s.serve(url("Gloaming.Json"), served(contents("Gloaming.Json")), "404");
        s.serve(
          url("Gloaming.Messaging"),
          served(contents("Gloaming.Messaging")),
        );
      });
      assert.equal(result.status, 1, result.stdout + result.stderr);
      assert.deepEqual(result.pushes, [
        push(result.packages, "Gloaming.Json", false),
      ]);
    },
  );

  for (const [name, entries] of [
    [
      "changed entry",
      contents("Gloaming.Messaging").map(([path, content]): Entry =>
        path.endsWith(".dll") ? [path, "other library"] : [path, content],
      ),
    ],
    [
      "extra entry",
      [...contents("Gloaming.Messaging"), ["lib/net10.0/extra.dll", "extra"]],
    ],
    ["missing entry", contents("Gloaming.Messaging").slice(1)],
  ] as const)
    await t.test(
      `different served content fails before any push: ${name}`,
      () => {
        const result = run((s) => {
          s.serve(url("Gloaming.Json"), served(contents("Gloaming.Json")));
          s.serve(url("Gloaming.Messaging"), served([...entries]));
        });
        assert.equal(result.status, 1, result.stdout + result.stderr);
        assert.match(
          result.stdout,
          /::error::Gloaming\.Messaging 0\.3\.0 on NuGet differs/,
        );
        assert.deepEqual(result.pushes, []);
      },
    );

  for (const [name, body, status] of [
    ["request failure", undefined, "offline"],
    ["server error", undefined, "500"],
    ["unreadable archive", "not a zip archive", undefined],
  ] as const)
    await t.test(
      `unavailable served content fails before any push: ${name}`,
      () => {
        const result = run((s) => {
          s.serve(url("Gloaming.Json"), served(contents("Gloaming.Json")));
          s.serve(url("Gloaming.Messaging"), body, status);
        });
        assert.equal(result.status, 1, result.stdout + result.stderr);
        assert.match(result.stdout, /::error::.*Gloaming\.Messaging 0\.3\.0/);
        assert.deepEqual(result.pushes, []);
      },
    );
});

test("npm publication proves a version the registry already serves is identical", async (t) => {
  const job = release.jobs["publish-npm"]!;
  const version = "0.2.0";
  const releaseSha = "a".repeat(40);
  const metadataUrl =
    "https://registry.npmjs.org/@oxface%2fmodular-monolith-patterns";
  const tarball = Buffer.from("prepared tarball");
  const sri = (bytes: Buffer) =>
    `sha512-${createHash("sha512").update(bytes).digest("base64")}`;
  const metadata = (dist: object | undefined) =>
    JSON.stringify({
      name: "@oxface/modular-monolith-patterns",
      versions: {
        "0.1.0": { dist: { integrity: sri(Buffer.from("older")) } },
        ...(dist && { [version]: { dist } }),
      },
    });

  const run = (
    arrange: (s: ReturnType<typeof registryScenario>) => void,
    githubSha = releaseSha,
  ) => {
    const scratch = mkdtempSync(join(tmpdir(), "release-npm-"));
    t.after(() => rmSync(scratch, { recursive: true, force: true }));
    const scenario = registryScenario(scratch);
    const file = join(
      scenario.packages,
      `oxface-modular-monolith-patterns-${version}.tgz`,
    );
    writeFileSync(file, tarball);
    arrange(scenario);
    const result = runJob(
      job,
      registryStubs,
      {
        ...scenario.env,
        VERSION: version,
        STUB_VERSION: version,
        RELEASE_SHA: releaseSha,
        GITHUB_SHA: githubSha,
      },
      scratch,
    );
    return {
      ...result,
      publishes: scenario.calls("npm publish"),
      publish:
        `npm publish ${file} --access public --provenance --ignore-scripts ` +
        "--registry https://registry.npmjs.org",
    };
  };

  await t.test("identical served content succeeds without publishing", () => {
    for (const githubSha of [releaseSha, "b".repeat(40)]) {
      const result = run(
        (s) => s.serve(metadataUrl, metadata({ integrity: sri(tarball) })),
        githubSha,
      );
      assert.equal(result.status, 0, result.stdout + result.stderr);
      assert.deepEqual(result.publishes, []);
    }
  });

  await t.test("a version the registry does not serve is published", () => {
    for (const arrange of [
      (s: ReturnType<typeof registryScenario>) =>
        s.serve(metadataUrl, metadata(undefined)),
      () => {},
    ]) {
      const result = run(arrange);
      assert.equal(result.status, 0, result.stdout + result.stderr);
      assert.deepEqual(result.publishes, [result.publish]);
    }
  });

  await t.test("publication from a run of another commit is refused", () => {
    const result = run(
      (s) => s.serve(metadataUrl, metadata(undefined)),
      "b".repeat(40),
    );
    assert.equal(result.status, 1, result.stdout + result.stderr);
    assert.match(result.stdout, /::error::.*new version/);
    assert.deepEqual(result.publishes, []);
  });

  await t.test("different served content fails without publishing", () => {
    const result = run((s) =>
      s.serve(
        metadataUrl,
        metadata({ integrity: sri(Buffer.from("other tarball")) }),
      ),
    );
    assert.equal(result.status, 1, result.stdout + result.stderr);
    assert.match(
      result.stdout,
      /::error::@oxface\/modular-monolith-patterns@0\.2\.0 on npm differs/,
    );
    assert.deepEqual(result.publishes, []);
  });

  for (const [name, body, status] of [
    ["request failure", metadata({ integrity: sri(tarball) }), "offline"],
    ["server error", metadata({ integrity: sri(tarball) }), "500"],
    ["unreadable metadata", "{ not json", undefined],
    ["no sha512 integrity", metadata({ shasum: "0".repeat(40) }), undefined],
  ] as const)
    await t.test(
      `unavailable served content fails without publishing: ${name}`,
      () => {
        const result = run((s) => s.serve(metadataUrl, body, status));
        assert.equal(result.status, 1, result.stdout + result.stderr);
        assert.match(
          result.stdout,
          /::error::.*@oxface\/modular-monolith-patterns@0\.2\.0/,
        );
        assert.deepEqual(result.publishes, []);
      },
    );
});

test("a failed registry job leaves its GitHub Release a draft", (context) => {
  const announce = release.jobs.announce!;
  assert.deepEqual(announce.needs, ["select", "publish-nuget", "publish-npm"]);
  const scratch = mkdtempSync(join(tmpdir(), "release-announce-"));
  context.after(() => rmSync(scratch, { recursive: true, force: true }));
  const log = join(scratch, "calls");
  writeFileSync(log, "");
  const gh = `gh() { printf 'gh %s\\n' "$*" >> "$STUB_LOG"; }\n`;
  const result = runJob(
    announce,
    gh,
    {
      STUB_LOG: log,
      NUGET_TAG: "gloaming-v0.3.0",
      NUGET_RESULT: "failure",
      NPM_TAG: "modular-monolith-patterns-v0.2.0",
      NPM_RESULT: "success",
    },
    scratch,
  );
  assert.equal(result.status, 1, result.stdout + result.stderr);
  assert.match(result.stdout, /::error::gloaming-v0\.3\.0 stays a draft/);
  assert.equal(
    readFileSync(log, "utf8"),
    "gh release edit modular-monolith-patterns-v0.2.0 --repo oxface/gloaming " +
      "--draft=false --latest=false\n",
  );
});
