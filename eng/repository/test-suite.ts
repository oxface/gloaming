// Runs the Wholesale system suite on the existing build, called by the root `test:app` script. In CI
// (`CI` set) it first prepares the runner for the browser journeys. With CI_REPORTS_DIR set it
// writes the reports and the Wholesale diagnostics there.
import { execFileSync, spawnSync } from "node:child_process";
import { existsSync, mkdirSync } from "node:fs";
import { homedir } from "node:os";
import { join, resolve } from "node:path";

const root = resolve(import.meta.dirname, "../..");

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

const env = { ...process.env };
if (process.env.CI) prepareBrowserJourneys(env);

const reports = resolve(
  root,
  process.env.CI_REPORTS_DIR || ".artifacts/reports",
  "system",
);
mkdirSync(reports, { recursive: true });
// The Wholesale host keeps AppHost state and recent logs beside the reports.
if (process.env.CI_REPORTS_DIR) env.WHOLESALE_RUNTIME_RESULTS = reports;

run(
  "dotnet",
  [
    "test",
    "--test-modules=**/bin/Debug/net11.0/*.SystemTests.dll",
    // A hung AppHost must not hold the job until its own limit. This limits the running tests, not
    // the whole command, and cancels them, which lets the host clean up.
    "--timeout=20m",
    "--no-progress",
    "--no-ansi",
    "--output=Normal",
    "--show-stdout=Failed",
    "--show-stderr=Failed",
    "--report-xunit-trx",
    "--report-xunit-markdown",
    "--results-directory-layout=per-module",
    `--results-directory=${reports}`,
  ],
  env,
);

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
