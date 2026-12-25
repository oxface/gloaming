// Runs one test suite with Nx: `node eng/repository/test-suite.ts <suite>`, called by the root
// `test`, `test:integration` and `test:app` scripts. With NX_BASE set (an ordinary pull request
// in CI) it runs the suite's projects that Nx finds affected between NX_BASE and NX_HEAD;
// otherwise every project of the suite. In CI (`CI` set) it runs the build that the `build` job
// made instead of building, and writes reports to CI_REPORTS_DIR when that is set.
import { execFileSync, spawnSync } from "node:child_process";
import { existsSync, mkdirSync } from "node:fs";
import { homedir } from "node:os";
import { join, resolve } from "node:path";

const root = resolve(import.meta.dirname, "../..");
const nx = resolve(root, "node_modules/.bin/nx");

// Suites are selected by project name (tests/STRATEGY.md#suite-suffixes).
const suites = {
  fast: { target: "test", projects: "*.Tests" },
  library: { target: "test", projects: "*.IntegrationTests" },
  system: { target: "test", projects: "*.SystemTests" },
} as const;

const name = process.argv[2];
if (name === undefined || !Object.hasOwn(suites, name)) {
  console.error(
    `Usage: node eng/repository/test-suite.ts <${Object.keys(suites).join("|")}>`,
  );
  process.exit(2);
}
const suite = suites[name as keyof typeof suites];
const ci = Boolean(process.env.CI);
const base = process.env.NX_BASE ?? "";
const head = process.env.NX_HEAD || "HEAD";
const reports = process.env.CI_REPORTS_DIR
  ? resolve(process.env.CI_REPORTS_DIR, name)
  : undefined;

const run = (command: string, args: string[], env = process.env) => {
  const result = spawnSync(command, args, { cwd: root, stdio: "inherit", env });
  if (result.error) throw result.error;
  if (result.status !== 0) process.exit(result.status ?? 1);
};
const read = (command: string, args: string[]) =>
  execFileSync(command, args, {
    cwd: root,
    encoding: "utf8",
    maxBuffer: 16 * 1024 * 1024,
  }).trim();

const selected = JSON.parse(
  read(nx, [
    "show",
    "projects",
    "--json",
    `--with-target=${suite.target}`,
    `--projects=${suite.projects}`,
    ...(base ? ["--affected", `--base=${base}`, `--head=${head}`] : []),
  ]),
) as string[];
if (selected.length === 0) {
  console.log(
    base
      ? `No ${name} project is affected between ${base} and ${head}; nothing to run.`
      : `No ${name} project exists; nothing to run.`,
  );
  process.exit(0);
}
console.log(
  `${base ? `Affected between ${base} and ${head}` : "All"} ${name} projects: ${selected.join(", ")}`,
);

const env = { ...process.env };
if (name === "system" && ci) prepareBrowserJourneys(env);

const args = [
  "run-many",
  `-t=${suite.target}`,
  `--projects=${selected.join(",")}`,
  "--outputStyle=static",
  ...(ci ? ["--excludeTaskDependencies"] : []),
  ...(ci ? ["--parallel=3"] : []),
];
if (reports) {
  mkdirSync(reports, { recursive: true });
  // nx.json names each project's reports after it, so suites can share the folder.
  args.push(`--results-directory=${reports}`);
  // The Wholesale host keeps AppHost state and recent logs here as well.
  if (name === "system") env.WHOLESALE_RUNTIME_RESULTS = reports;
}

if (name === "system")
  // A hung AppHost must not hold the job until its timeout; SIGINT lets the host clean up.
  run("timeout", ["--signal=INT", "--kill-after=20s", "20m", nx, ...args], env);
else run(nx, args, env);

// The Wholesale journeys need the Aspire CLI bundle of the AppHost's SDK, a trusted development
// HTTPS certificate and Playwright's Chromium. Developers set these up once
// (samples/Wholesale/AppHost); a CI runner starts without them.
function prepareBrowserJourneys(env: NodeJS.ProcessEnv) {
  const aspire = read("dotnet", [
    "msbuild",
    "samples/Wholesale/AppHost/Wholesale.AppHost.csproj",
    "-getProperty:AspireHostingSDKVersion",
    "-nologo",
  ]);
  run("dotnet", [
    "tool",
    "install",
    "--global",
    "Aspire.Cli",
    "--version",
    aspire,
  ]);
  const home = homedir();
  // The AppHost build extracts the bundle into ~/.aspire when it finds none and records the
  // orchestrator and dashboard paths there. That happened on the build runner; this one only
  // restored the build outputs, so it extracts the same bundle to the same paths.
  run("aspire", [
    "setup",
    "--install-path",
    join(home, ".aspire"),
    "--non-interactive",
    "--nologo",
  ]);

  const legacy = join(home, ".pki/nssdb");
  const nssDb = existsSync(legacy)
    ? legacy
    : join(
        process.env.XDG_DATA_HOME || join(home, ".local/share"),
        "pki/nssdb",
      );
  mkdirSync(nssDb, { recursive: true });
  if (!existsSync(join(nssDb, "cert9.db")))
    run("certutil", ["-N", "--empty-password", "-d", `sql:${nssDb}`]);
  env.DOTNET_DEV_CERTS_NSSDB_PATHS = nssDb;
  env.SSL_CERT_DIR = `${join(home, ".aspnet/dev-certs/trust")}:${env.SSL_CERT_DIR || "/etc/ssl/certs"}`;
  run("dotnet", ["dev-certs", "https", "--trust"], env);
  run("dotnet", ["dev-certs", "https", "--check", "--trust"], env);

  run("pwsh", [
    "samples/Wholesale/SystemTests/bin/Debug/net11.0/playwright.ps1",
    "install",
    "--with-deps",
    "chromium",
  ]);
}
