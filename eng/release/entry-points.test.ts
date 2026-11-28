import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { resolve } from "node:path";
import test from "node:test";

// A nested npm invocation previously consumed --version itself and returned success
// without running either proof. Exercise the public entry point, including that flag.
for (const script of ["verify:packages", "verify:kafka"]) {
  test(`${script} forwards version and other arguments to the proof runner`, () => {
    const result = spawnSync(
      process.platform === "win32" ? "npm.cmd" : "npm",
      ["run", script, "--", "--version", "0.1.0", "--unexpected-proof-option"],
      {
        cwd: resolve(import.meta.dirname, "../.."),
        encoding: "utf8",
        timeout: 30_000,
        env: {
          ...process.env,
          GLOAMING_PACKAGE_TEST_CONNECTION_STRING: "unused CLI proof",
        },
      },
    );
    assert.ifError(result.error);
    assert.notEqual(result.status, 0);
    assert.match(result.stderr, /ERR_PARSE_ARGS_UNKNOWN_OPTION/);
  });
}
