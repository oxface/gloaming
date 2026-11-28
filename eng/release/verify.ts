import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import {
  cpSync,
  existsSync,
  mkdirSync,
  mkdtempSync,
  readFileSync,
  rmSync,
  writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { parseArgs } from "node:util";
import {
  basename,
  dirname,
  isAbsolute,
  join,
  relative,
  resolve,
  sep,
} from "node:path";
import { XMLParser, XMLValidator } from "fast-xml-parser";
import { libraryPackages } from "./packages.ts";
import {
  isolateConsumerBuild,
  nativePackage,
  preparePackageProof,
} from "./package-proof.ts";
import { archiveHash, repositoryUrl, sourceIdentity } from "./release-set.ts";

const root = resolve(import.meta.dirname, "../..");
const dotnet = process.env.DOTNET_HOST_PATH ?? "dotnet";
const connection = process.env.GLOAMING_PACKAGE_TEST_CONNECTION_STRING;
assert(
  connection,
  "Set GLOAMING_PACKAGE_TEST_CONNECTION_STRING to a PostgreSQL connection with CREATEDB and CREATEROLE permissions; full verification never skips PostgreSQL.",
);
const { values } = parseArgs({
  options: { manifest: { type: "string" }, output: { type: "string" } },
  allowPositionals: false,
});
const existingManifest = values.manifest
  ? resolve(root, values.manifest)
  : undefined;
const scratch = values.output
  ? resolve(root, values.output)
  : mkdtempSync(join(tmpdir(), "gloaming-package-proof-"));
if (values.output) {
  assert(!existsSync(scratch), "Verification output must be a new directory.");
  mkdirSync(scratch, { recursive: true });
}
const parser = new XMLParser({
  ignoreAttributes: false,
  attributeNamePrefix: "",
  parseTagValue: false,
});
const xml = (value: string): string =>
  value
    .replaceAll("&", "&amp;")
    .replaceAll('"', "&quot;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;");
const array = <T>(value: T | T[] | undefined): T[] =>
  value === undefined ? [] : Array.isArray(value) ? value : [value];
let logNumber = 0;

function run(
  command: string,
  args: string[],
  cwd = root,
  env = process.env,
  succeeds = true,
): string {
  console.log(`> ${command} ${args.join(" ")}`);
  const result = spawnSync(command, args, {
    cwd,
    env,
    encoding: "utf8",
    maxBuffer: 50 * 1024 * 1024,
    timeout: 600_000,
  });
  const output = (result.stdout ?? "") + (result.stderr ?? "");
  // The credential is passed only through the inherited environment, never command arguments.
  const safe = output.replaceAll(connection!, "[redacted connection]");
  const log = join(
    scratch,
    `${String(++logNumber).padStart(3, "0")}-${basename(command)}.log`,
  );
  writeFileSync(log, safe);
  assert(!result.error, `${command}: ${result.error?.message}; log: ${log}`);
  assert.equal(
    result.status === 0,
    succeeds,
    `${command} failed (${result.status}); log: ${log}\n${safe}`,
  );
  return safe;
}

function readXml(file: string): unknown {
  const source = readFileSync(file, "utf8");
  assert.equal(XMLValidator.validate(source), true, `Invalid XML: ${file}`);
  return parser.parse(source) as unknown;
}

interface Project {
  Project: {
    ItemGroup?:
      | { ProjectReference?: { Include: string } | { Include: string }[] }
      | { ProjectReference?: { Include: string } | { Include: string }[] }[];
  };
}

interface ConsumerProfile {
  name: string;
  source: string | undefined;
  ids: string[];
  external: { id: string; version: string }[];
  gloamingClosure?: string[];
  additionalSources?: string[];
}
interface Dependency {
  id: string;
  version: string;
}
interface Nuspec {
  package: {
    metadata: {
      id: string;
      version: string;
      authors: string;
      license: { type: string; "#text": string };
      readme: string;
      repository: { type: string; url: string };
      dependencies?: {
        group?:
          | { dependency?: Dependency | Dependency[] }
          | { dependency?: Dependency | Dependency[] }[];
      };
    };
  };
}
const packages = libraryPackages(root);
assert.equal(
  packages.length,
  29,
  "Review the package inventory when adding/removing libraries.",
);

function readmeFor(project: string): string {
  const local = join(dirname(project), "README.md");
  return existsSync(local) ? local : join(dirname(project), "../README.md");
}

const readmeRef = run("git", ["rev-parse", "HEAD"]).trim();

function renderReadme(file: string): string {
  return readFileSync(file, "utf8").replace(
    /\]\(([^\s)]+)\)/g,
    (match: string, target: string) => {
      if (/^(?:[a-z][a-z0-9+.-]*:|#|\/\/)/i.test(target)) return match;
      const [path, fragment] = target.split("#", 2);
      assert(
        path && !isAbsolute(path),
        `Unsupported README link: ${file}: ${target}`,
      );
      const destination = resolve(
        dirname(file),
        decodeURIComponent(path).replaceAll("\\", sep),
      );
      assert(
        existsSync(destination),
        `Broken README link: ${relative(root, file)} -> ${target}`,
      );
      const repoPath = relative(root, destination)
        .split(sep)
        .map((segment) =>
          encodeURIComponent(segment).replace(
            /[!'()*]/g,
            (character) =>
              `%${character.charCodeAt(0).toString(16).toUpperCase()}`,
          ),
        )
        .join("/");
      assert(
        !repoPath.startsWith("../"),
        `README link escapes repository: ${target}`,
      );
      return `](${repositoryUrl}/blob/${readmeRef}/${repoPath}${fragment ? `#${fragment}` : ""})`;
    },
  );
}

const indexBefore = run("git", ["diff", "--cached", "--binary"]);
console.log(`Local package proof; artifacts and logs: ${scratch}`);

try {
  // Exercise the native SDK task against independent literal expectations, including
  // encoded path segments and both separator spellings, before packing real libraries.
  const rendererRoot = join(scratch, "readme-renderer");
  mkdirSync(join(rendererRoot, "docs"), { recursive: true });
  writeFileSync(
    join(rendererRoot, "docs", "owner's résumé (v1).md"),
    "# Fixture\n",
  );
  writeFileSync(join(scratch, "outside.md"), "# Outside\n");
  const rendererSource = join(rendererRoot, "README.md");
  const rendererOutput = join(scratch, "rendered-README.md");
  const rendererProject = join(scratch, "readme-renderer.proj");
  writeFileSync(
    rendererProject,
    `<Project><PropertyGroup><IsGloamingPackage>true</IsGloamingPackage></PropertyGroup><Import Project="${xml(join(root, "src", "Directory.Build.targets"))}"/><Target Name="RenderProof"><RenderGloamingPackageReadme SourceFile="${xml(rendererSource)}" RepositoryRoot="${xml(rendererRoot)}" RepositoryUrl="https://github.com/example/proof" DestinationFile="${xml(rendererOutput)}"/></Target></Project>`,
  );
  const encodedPath = "owner%27s%20r%C3%A9sum%C3%A9%20%28v1%29.md";
  writeFileSync(
    rendererSource,
    `[posix](docs/${encodedPath}#scope)\n[windows](docs\\${encodedPath})\n[external](https://example.test/help#x)\n[anchor](#local)\n[directory](docs/)\n`,
  );
  const expectedRenderer = `[posix](https://github.com/example/proof/blob/main/docs/${encodedPath}#scope)\n[windows](https://github.com/example/proof/blob/main/docs/${encodedPath})\n[external](https://example.test/help#x)\n[anchor](#local)\n[directory](https://github.com/example/proof/blob/main/docs)\n`;
  run(dotnet, ["msbuild", rendererProject, "-t:RenderProof", "-nologo"]);
  assert.equal(readFileSync(rendererOutput, "utf8"), expectedRenderer);
  for (const [input, message] of [
    ["[missing](docs/absent.md)", "Broken README link"],
    ["[escape](../outside.md)", "README link escapes repository"],
  ]) {
    writeFileSync(rendererSource, input!);
    const failure = run(
      dotnet,
      ["msbuild", rendererProject, "-t:RenderProof", "-nologo"],
      root,
      process.env,
      false,
    );
    assert(failure.includes(message!));
    assert.equal(readFileSync(rendererOutput, "utf8"), expectedRenderer);
  }
  console.log(
    "PASS native README rendering: encoded paths, both separators, external/anchor links, missing targets and repository escape rejection",
  );

  for (const item of packages) {
    const rendered = join(scratch, `${item.id}.README.md`);
    writeFileSync(rendered, renderReadme(readmeFor(item.project)));
  }
  const proof = preparePackageProof(root, scratch, run, existingManifest);
  const revision = run("git", ["rev-parse", "HEAD"]).trim();
  const inputs = run("git", [
    "ls-files",
    "--cached",
    "--others",
    "--exclude-standard",
    "-z",
  ])
    .split("\0")
    .filter(Boolean);
  assert.equal(
    proof.snapshot.source.revision,
    revision,
    "Verify using the package set's source revision.",
  );
  assert.equal(
    proof.snapshot.source.sha256,
    sourceIdentity(root, inputs).sha256,
    "Source inputs changed since packing; do not certify different sources.",
  );
  if (proof.snapshot.kind === "release")
    assert.equal(
      run("git", ["status", "--porcelain=v1", "--untracked-files=normal"]),
      "",
      "Release verification needs clean committed inputs.",
    );
  const { version, feed, env: consumerEnv } = proof;
  const unzip = join(scratch, "unzip.proj");
  writeFileSync(
    unzip,
    `<Project><Target Name="Extract"><Unzip SourceFiles="$(Archive)" DestinationFolder="$(Destination)" /></Target></Project>`,
  );
  const metadataConsumer = join(scratch, "package-metadata");
  mkdirSync(metadataConsumer);
  writeFileSync(
    join(metadataConsumer, "Program.cs"),
    readFileSync(join(import.meta.dirname, "consumers/PackageMetadata.cs")),
  );
  writeFileSync(
    join(metadataConsumer, "Metadata.csproj"),
    '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><TreatWarningsAsErrors>true</TreatWarningsAsErrors></PropertyGroup></Project>',
  );
  run(
    dotnet,
    ["build", "--configuration", "Release", "--nologo"],
    metadataConsumer,
  );
  const manifest: object[] = [];
  for (const item of packages) {
    const archive = join(feed, `${item.id}.${version}.nupkg`);
    assert(existsSync(archive), `Missing package: ${archive}`);
    const extracted = join(scratch, "unpacked", item.id);
    run(dotnet, [
      "msbuild",
      unzip,
      "-t:Extract",
      `-p:Archive=${archive}`,
      `-p:Destination=${extracted}`,
      "-nologo",
    ]);
    for (const directory of ["build", "buildTransitive", "tools"])
      assert(
        !existsSync(join(extracted, directory)),
        `Repository pack preparation leaked into ${item.id}: ${directory}`,
      );
    const symbols = join(feed, `${item.id}.${version}.snupkg`);
    const symbolDirectory = join(scratch, "symbols", item.id);
    run(dotnet, [
      "msbuild",
      unzip,
      "-t:Extract",
      `-p:Archive=${symbols}`,
      `-p:Destination=${symbolDirectory}`,
      "-nologo",
    ]);
    run(dotnet, [
      join(metadataConsumer, "bin/Release/net10.0/Metadata.dll"),
      join(extracted, "lib/net10.0", `${item.id}.dll`),
      join(symbolDirectory, "lib/net10.0", `${item.id}.pdb`),
      proof.snapshot.source.revision,
      version,
    ]);
    const metadata = (readXml(join(extracted, `${item.id}.nuspec`)) as Nuspec)
      .package.metadata;
    assert.equal(metadata.id, item.id);
    assert.equal(metadata.version, version);
    assert.equal(metadata.authors, "oxface");
    assert.equal(metadata.license.type, "expression");
    assert.equal(metadata.license["#text"], "Apache-2.0");
    assert.equal(metadata.repository.type, "git");
    assert.equal(metadata.repository.url, repositoryUrl);
    assert.equal(
      (metadata.repository as { commit?: string }).commit,
      proof.snapshot.source.revision,
    );
    assert.equal(metadata.readme, "README.md");
    assert.equal(
      readFileSync(join(extracted, "README.md"), "utf8"),
      readFileSync(join(scratch, `${item.id}.README.md`), "utf8"),
    );
    assert(
      existsSync(join(extracted, "lib", "net10.0", `${item.id}.dll`)),
      "Missing assembly.",
    );
    const docs = readXml(
      join(extracted, "lib", "net10.0", `${item.id}.xml`),
    ) as { doc: { assembly: { name: string }; members: unknown } };
    assert.equal(docs.doc.assembly.name, item.id);
    assert(docs.doc.members, "Missing XML documentation members.");
    const dependencies = array(metadata.dependencies?.group).flatMap((group) =>
      array(group.dependency),
    );
    const internal = dependencies.filter((dependency) =>
      dependency.id.startsWith("Gloaming."),
    );
    const project = readXml(item.project) as Project;
    const expected = array(project.Project.ItemGroup)
      .flatMap((group) => array(group.ProjectReference))
      .map((ref) => basename(ref.Include, ".csproj"))
      .sort();
    assert.deepEqual(
      internal.map((dependency) => dependency.id).sort(),
      expected,
      `Wrong dependency graph: ${item.id}`,
    );
    for (const dependency of internal)
      assert(
        [version, `[${version}]`].includes(dependency.version),
        `Wrong internal dependency version: ${item.id} -> ${dependency.id} ${dependency.version}`,
      );
    manifest.push({
      id: item.id,
      version,
      sha256: createHash("sha256").update(readFileSync(archive)).digest("hex"),
      dependencies,
    });
  }

  const dependencyInjection = nativePackage(
    root,
    "Microsoft.Extensions.DependencyInjection",
  );
  const postgresProvider = nativePackage(
    root,
    "Npgsql.EntityFrameworkCore.PostgreSQL",
  );
  const profiles: ConsumerProfile[] = [
    {
      name: "relational-ownership",
      source: "RelationalOwnership.cs",
      ids: ["Gloaming.Persistence.EntityFrameworkCore"],
      external: [postgresProvider],
      additionalSources: [
        "RelationalDocumentsContext.cs",
        "RelationalOwnershipJourney.cs",
        "ValueShapeJourney.cs",
      ].map(
        (name) =>
          `src/Gloaming.Persistence/tests/Fixtures/RelationalOwnership/${name}`,
      ),
      gloamingClosure: [
        "Gloaming.EntityFrameworkCore",
        "Gloaming.Persistence.EntityFrameworkCore",
      ],
    },
    {
      name: "json-ownership",
      source: "JsonOwnership.cs",
      ids: ["Gloaming.Persistence.EntityFrameworkCore"],
      external: [postgresProvider],
      additionalSources: [
        "JsonDocumentsContext.cs",
        "JsonOwnershipJourney.cs",
      ].map(
        (name) =>
          `src/Gloaming.Persistence/tests/Fixtures/JsonOwnership/${name}`,
      ),
      gloamingClosure: [
        "Gloaming.EntityFrameworkCore",
        "Gloaming.Persistence.EntityFrameworkCore",
      ],
    },
    {
      name: "evaluations",
      source: "Evaluations.cs",
      ids: ["Gloaming.Evaluations"],
      external: [],
      gloamingClosure: ["Gloaming.Evaluations"],
    },
    {
      name: "workflow-evaluations",
      source: "WorkflowEvaluations.cs",
      ids: ["Gloaming.Evaluations"],
      external: [
        nativePackage(root, "Microsoft.Agents.AI"),
        nativePackage(root, "Microsoft.Agents.AI.Workflows"),
        nativePackage(root, "Microsoft.Extensions.AI.Evaluation.Reporting"),
      ],
      additionalSources: [
        "src/Gloaming.Evaluations/samples/WorkflowEvaluationDemo/DocumentEvaluations.cs",
      ],
      gloamingClosure: ["Gloaming.Evaluations"],
    },
    {
      name: "agent-persistence",
      source: "AgentPersistence.cs",
      ids: [
        "Gloaming.Agents.EntityFrameworkCore",
        "Gloaming.Agents.Workflows",
        "Gloaming.Agents.Workflows.EntityFrameworkCore",
        "Gloaming.Conversations.EntityFrameworkCore",
      ],
      external: [postgresProvider, nativePackage(root, "Microsoft.Agents.AI")],
      additionalSources: [
        ...["DemoContext.cs", "DemoWorkflow.cs", "AdoptionJourney.cs"].map(
          (name) => `src/Gloaming.Agents/samples/AgentPersistenceDemo/${name}`,
        ),
        "src/Gloaming.Agents/tests/Fixtures/RetainedHistory/RetainedHistoryJourney.cs",
        "src/Gloaming.Agents/tests/Fixtures/RetainedHistory/RetainedNativeHistory.json",
      ],
    },
    {
      name: "agent-history",
      source: "AgentHistory.cs",
      ids: ["Gloaming.Agents.EntityFrameworkCore"],
      external: [],
    },
    {
      name: "native-workflows",
      source: "NativeWorkflows.cs",
      ids: ["Gloaming.Agents.Workflows"],
      external: [],
      additionalSources: [
        "src/Gloaming.Agents/tests/Fixtures/ReviewedAgent/ReviewedAgentJourney.cs",
      ],
      gloamingClosure: ["Gloaming.Agents.Workflows"],
    },
    {
      name: "agent-checkpoints",
      source: "AgentCheckpoints.cs",
      ids: ["Gloaming.Agents.Workflows.EntityFrameworkCore"],
      external: [],
    },
    {
      name: "conversation-transcript",
      source: "ConversationTranscript.cs",
      ids: ["Gloaming.Conversations.EntityFrameworkCore"],
      external: [],
    },
    {
      name: "core",
      source: "Core.cs",
      ids: ["Gloaming.ActorIdentity", "Gloaming.Tenancy"],
      external: [],
    },
    {
      name: "events",
      source: "Events.cs",
      ids: ["Gloaming.Events.Serialization", "Gloaming.Events.History"],
      external: [],
    },
    {
      name: "event-storage",
      source: "EventStorage.cs",
      ids: ["Gloaming.EventSourcing.EntityFrameworkCore"],
      external: [postgresProvider],
      gloamingClosure: [
        "Gloaming.EntityFrameworkCore",
        "Gloaming.Events.History",
        "Gloaming.EventSourcing",
        "Gloaming.EventSourcing.EntityFrameworkCore",
      ],
    },
    {
      name: "event-feed",
      source: "EventFeed.cs",
      ids: ["Gloaming.EventSourcing.EntityFrameworkCore.Postgres"],
      external: [dependencyInjection],
      gloamingClosure: ["Gloaming.EventSourcing.EntityFrameworkCore.Postgres"],
    },
    {
      name: "event-reactions",
      source: "EventReactions.cs",
      ids: ["Gloaming.EventReactions.EntityFrameworkCore"],
      external: [dependencyInjection, postgresProvider],
      gloamingClosure: [
        "Gloaming.EntityFrameworkCore",
        "Gloaming.EventReactions",
        "Gloaming.EventReactions.EntityFrameworkCore",
      ],
    },
    {
      name: "http-establishment",
      source: "HttpEstablishment.cs",
      ids: ["Gloaming.ActorIdentity.AspNetCore", "Gloaming.Tenancy.AspNetCore"],
      external: [],
      gloamingClosure: [
        "Gloaming.ActorIdentity",
        "Gloaming.ActorIdentity.AspNetCore",
        "Gloaming.Tenancy",
        "Gloaming.Tenancy.AspNetCore",
      ],
    },
    {
      name: "row-security",
      source: "RowSecurity.cs",
      ids: ["Gloaming.Persistence.EntityFrameworkCore.Postgres"],
      external: [dependencyInjection, postgresProvider],
      gloamingClosure: [
        "Gloaming.EntityFrameworkCore",
        "Gloaming.Persistence.EntityFrameworkCore",
        "Gloaming.Persistence.EntityFrameworkCore.Postgres",
        "Gloaming.Tenancy",
      ],
    },
    {
      name: "due-intents",
      source: "DueIntents.cs",
      ids: ["Gloaming.Messaging.EntityFrameworkCore.Postgres"],
      external: [],
      gloamingClosure: [
        "Gloaming.EntityFrameworkCore",
        "Gloaming.Messaging",
        "Gloaming.Messaging.EntityFrameworkCore",
        "Gloaming.Messaging.EntityFrameworkCore.Postgres",
      ],
    },
    {
      name: "recurrence",
      source: "Recurrence.cs",
      ids: ["Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres"],
      external: [],
      gloamingClosure: [
        "Gloaming.EntityFrameworkCore",
        "Gloaming.Messaging",
        "Gloaming.Messaging.EntityFrameworkCore",
        "Gloaming.Messaging.EntityFrameworkCore.Postgres",
        "Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres",
      ],
    },
    {
      name: "contributions",
      source: "Contributions.cs",
      ids: ["Gloaming.Messaging.EntityFrameworkCore.Postgres"],
      external: [],
      gloamingClosure: [
        "Gloaming.EntityFrameworkCore",
        "Gloaming.Messaging",
        "Gloaming.Messaging.EntityFrameworkCore",
        "Gloaming.Messaging.EntityFrameworkCore.Postgres",
      ],
    },
    {
      name: "wakeups",
      source: "Wakeups.cs",
      ids: ["Gloaming.Messaging.EntityFrameworkCore.Postgres"],
      external: [dependencyInjection],
      gloamingClosure: [
        "Gloaming.EntityFrameworkCore",
        "Gloaming.Messaging",
        "Gloaming.Messaging.EntityFrameworkCore",
        "Gloaming.Messaging.EntityFrameworkCore.Postgres",
      ],
    },
    {
      name: "personnel-slice",
      source: "PersonnelSlice.cs",
      ids: [
        "Gloaming.Tenancy",
        "Gloaming.Persistence.EntityFrameworkCore",
        "Gloaming.Auditing.EntityFrameworkCore",
      ],
      external: [postgresProvider],
      gloamingClosure: [
        "Gloaming.ActorIdentity",
        "Gloaming.Auditing.EntityFrameworkCore",
        "Gloaming.EntityFrameworkCore",
        "Gloaming.Persistence.EntityFrameworkCore",
        "Gloaming.Tenancy",
      ],
    },
    {
      name: "postgres",
      source: "Postgres.cs",
      ids: [
        "Gloaming.Persistence.EntityFrameworkCore",
        "Gloaming.Messaging.EntityFrameworkCore.Postgres",
        "Gloaming.Auditing.EntityFrameworkCore",
      ],
      external: [dependencyInjection],
    },
    {
      name: "hosting",
      source: "Hosting.cs",
      ids: ["Gloaming.Messaging.EntityFrameworkCore.Hosting"],
      external: [dependencyInjection],
    },
    {
      name: "workflows",
      source: "Workflows.cs",
      ids: [
        "Gloaming.Messaging.Workflows.EntityFrameworkCore",
        "Gloaming.Messaging.EntityFrameworkCore.Postgres",
      ],
      external: [dependencyInjection],
    },
    {
      name: "all-packages",
      source: undefined,
      ids: packages.map((item) => item.id),
      external: [],
    },
    {
      name: "command-receipts",
      source: "CommandReceipts.cs",
      ids: ["Gloaming.CommandReceipts.EntityFrameworkCore.Postgres"],
      external: [dependencyInjection],
    },
  ];
  for (const profile of profiles) {
    const directory = join(scratch, "consumers", profile.name);
    mkdirSync(directory, { recursive: true });
    for (const file of profile.additionalSources ?? []) {
      writeFileSync(
        join(directory, basename(file)),
        readFileSync(join(root, file), "utf8"),
      );
    }
    writeFileSync(
      join(directory, "Program.cs"),
      profile.source
        ? readFileSync(
            join(import.meta.dirname, "consumers", profile.source),
            "utf8",
          )
        : `Console.WriteLine("PASS all ${packages.length} package references compile together");`,
    );
    writeFileSync(
      join(directory, "Consumer.csproj"),
      `<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><TreatWarningsAsErrors>true</TreatWarningsAsErrors><RestorePackagesWithLockFile>true</RestorePackagesWithLockFile></PropertyGroup><ItemGroup><None Update="RetainedNativeHistory.json" CopyToOutputDirectory="PreserveNewest"/>${profile.ids.map((id) => `<PackageReference Include="${id}" Version="[${version}]"/>`).join("")}${profile.external.map(({ id, version }) => `<PackageReference Include="${id}" Version="${version}"/>`).join("")}</ItemGroup></Project>`,
    );
    const expected = new Set(profile.ids);
    // Expand the reviewed project graph only for the selected roots.
    const expand = (id: string): void => {
      const item = packages.find((item) => item.id === id)!;
      const project = readXml(item.project) as Project;
      for (const ref of array(project.Project.ItemGroup).flatMap((group) =>
        array(group.ProjectReference),
      )) {
        const dependency = basename(ref.Include, ".csproj");
        if (!expected.has(dependency)) {
          expected.add(dependency);
          expand(dependency);
        }
      }
    };
    for (const id of profile.ids) expand(id);

    const restored = proof.restore(directory, [...expected]);
    let profileEnv = consumerEnv;
    if (
      profile.name === "agent-persistence" ||
      profile.name === "workflow-evaluations" ||
      profile.name === "json-ownership" ||
      profile.name === "relational-ownership"
    ) {
      const lockedCache = join(scratch, `${profile.name}-locked-packages`);
      assert(
        !existsSync(lockedCache),
        "Locked restore requires a second empty cache.",
      );
      proof.restore(directory, [...expected], lockedCache);
      profileEnv = { ...consumerEnv, NUGET_PACKAGES: lockedCache };
    }
    const { gloaming } = restored;
    assert.equal(
      restored.packages.some((name) =>
        name.startsWith("Microsoft.Extensions.Hosting.Abstractions/"),
      ),
      expected.has("Gloaming.Messaging.EntityFrameworkCore.Hosting"),
      `Hosting dependency must follow explicit worker selection in ${profile.name}`,
    );
    if (profile.name === "workflows")
      assert(
        !restored.packages.some((name) => name.startsWith("RabbitMQ.Client/")),
        "Continuation execution must not select a transport client.",
      );
    if (profile.gloamingClosure)
      assert.deepEqual(
        gloaming.map((name) => name.split("/")[0]!).sort(),
        [...profile.gloamingClosure].sort(),
        `${profile.name} must remain independently adoptable without other Gloaming families.`,
      );
    run(
      dotnet,
      [
        "run",
        "--project",
        "Consumer.csproj",
        "--configuration",
        "Release",
        "--no-restore",
        "--nologo",
      ],
      directory,
      profileEnv,
    );
    console.log(
      `PASS ${profile.name}: ${gloaming.length} Gloaming packages; zero ProjectReferences; isolated package cache`,
    );
  }
  writeFileSync(
    join(scratch, "manifest.json"),
    JSON.stringify(
      {
        status: "passed",
        version,
        packageSetSha256: archiveHash(
          existingManifest ?? join(feed, `gloaming.${version}.json`),
        ),
        source: proof.snapshot.source,
        kind: proof.snapshot.kind,
        inputManifest:
          existingManifest ?? join(feed, `gloaming.${version}.json`),
        packages: manifest,
        profiles: profiles.map((profile) => profile.name),
        verifiedAt: new Date().toISOString(),
      },
      null,
      2,
    ) + "\n",
  );
  console.log(
    `PASS release package/adoption proof. Evidence: ${join(scratch, "manifest.json")}`,
  );
  const retained = join(
    root,
    ".artifacts",
    "package-adoption",
    version,
    ...(existingManifest ? [basename(scratch)] : []),
  );
  assert(
    !existsSync(retained),
    "Do not overwrite an existing retained package snapshot.",
  );
  const retainedFeed = join(retained, "feed");
  cpSync(feed, retainedFeed, {
    recursive: true,
    errorOnExist: true,
    force: false,
  });
  isolateConsumerBuild(retained);
  cpSync(join(root, "global.json"), join(retained, "global.json"));
  const retainedConsumer = join(retained, "agent-consumer");
  mkdirSync(retainedConsumer, { recursive: true });
  for (const file of [
    "Program.cs",
    "DemoContext.cs",
    "DemoWorkflow.cs",
    "AdoptionJourney.cs",
    "RetainedHistoryJourney.cs",
    "RetainedNativeHistory.json",
    "Consumer.csproj",
    "packages.lock.json",
  ]) {
    writeFileSync(
      join(retainedConsumer, file),
      readFileSync(join(scratch, "consumers", "agent-persistence", file)),
    );
  }
  writeFileSync(
    join(retainedConsumer, "NuGet.Config"),
    `<configuration><packageSources><clear/><add key="gloaming" value="${xml(retainedFeed)}"/><add key="nuget.org" value="https://api.nuget.org/v3/index.json"/></packageSources><packageSourceMapping><clear/><packageSource key="gloaming"><package pattern="Gloaming.*"/></packageSource><packageSource key="nuget.org"><package pattern="*"/></packageSource></packageSourceMapping></configuration>`,
  );
  const evaluationConsumer = join(retained, "evaluation-consumer");
  mkdirSync(evaluationConsumer, { recursive: true });
  for (const file of [
    "Program.cs",
    "DocumentEvaluations.cs",
    "Consumer.csproj",
    "packages.lock.json",
  ]) {
    writeFileSync(
      join(evaluationConsumer, file),
      readFileSync(join(scratch, "consumers", "workflow-evaluations", file)),
    );
  }
  writeFileSync(
    join(evaluationConsumer, "NuGet.Config"),
    readFileSync(join(retainedConsumer, "NuGet.Config")),
  );
  const jsonConsumer = join(retained, "json-ownership-consumer");
  mkdirSync(jsonConsumer, { recursive: true });
  for (const file of [
    "Program.cs",
    "JsonDocumentsContext.cs",
    "JsonOwnershipJourney.cs",
    "Consumer.csproj",
    "packages.lock.json",
  ]) {
    writeFileSync(
      join(jsonConsumer, file),
      readFileSync(join(scratch, "consumers", "json-ownership", file)),
    );
  }
  writeFileSync(
    join(jsonConsumer, "NuGet.Config"),
    readFileSync(join(retainedConsumer, "NuGet.Config")),
  );
  const relationalConsumer = join(retained, "relational-ownership-consumer");
  mkdirSync(relationalConsumer, { recursive: true });
  for (const file of [
    "Program.cs",
    "RelationalDocumentsContext.cs",
    "RelationalOwnershipJourney.cs",
    "ValueShapeJourney.cs",
    "Consumer.csproj",
    "packages.lock.json",
  ]) {
    writeFileSync(
      join(relationalConsumer, file),
      readFileSync(join(scratch, "consumers", "relational-ownership", file)),
    );
  }
  writeFileSync(
    join(relationalConsumer, "NuGet.Config"),
    readFileSync(join(retainedConsumer, "NuGet.Config")),
  );
  writeFileSync(
    join(retained, "manifest.json"),
    JSON.stringify(
      {
        version,
        feed: retainedFeed,
        evidence: join(scratch, "manifest.json"),
        consumers: {
          agents: retainedConsumer,
          evaluations: evaluationConsumer,
          jsonOwnership: jsonConsumer,
          relationalOwnership: relationalConsumer,
        },
        source: (
          JSON.parse(
            readFileSync(join(feed, `gloaming.${version}.json`), "utf8"),
          ) as { source: unknown }
        ).source,
        packages: manifest,
      },
      null,
      2,
    ) + "\n",
  );
  console.log(
    `Retained exact local packages: ${retainedFeed}\nPackage-only agent consumer: ${retainedConsumer}\nPackage-only evaluation consumer: ${evaluationConsumer}\nDelivery manifest: ${join(retained, "manifest.json")}`,
  );
} finally {
  assert.equal(
    run("git", ["diff", "--cached", "--binary"]),
    indexBefore,
    "The staged review snapshot changed during verification.",
  );
  // Keep packages, consumers and logs for owner inspection; never retain credentials in files.
  rmSync(join(scratch, "NuGet.Config"), { force: true });
}
