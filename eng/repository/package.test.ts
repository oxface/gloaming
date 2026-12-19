import assert from "node:assert/strict";
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import test from "node:test";
import { unexpectedPackages } from "./package.ts";

// A published package ID cannot be deleted, and the release pushes every packed archive.
test("the pack ships exactly each src package with its symbols", (context) => {
  const root = mkdtempSync(join(tmpdir(), "gloaming-package-set-"));
  context.after(() => rmSync(root, { recursive: true, force: true }));
  for (const project of [
    "src/Gloaming.A/Gloaming.A/Gloaming.A.csproj",
    "src/Gloaming.A/Gloaming.A.Extra/Gloaming.A.Extra.csproj",
    "src/Gloaming.A/tests/A.Tests/A.Tests.csproj",
    "tests/Support/Fixture/TestSupport.Fixture.csproj",
  ]) {
    mkdirSync(dirname(join(root, project)), { recursive: true });
    writeFileSync(join(root, project), "<Project />");
  }
  const shipping = [
    "Gloaming.A.0.4.0.nupkg",
    "Gloaming.A.0.4.0.snupkg",
    "Gloaming.A.Extra.0.4.0.nupkg",
    "Gloaming.A.Extra.0.4.0.snupkg",
  ];
  const check = (packed: string[]) => unexpectedPackages(root, "0.4.0", packed);

  assert.deepEqual(check(shipping), { missing: [], extra: [] });
  assert.deepEqual(check([...shipping, "TestSupport.Fixture.1.0.0.nupkg"]), {
    missing: [],
    extra: ["TestSupport.Fixture.1.0.0.nupkg"],
  });
  assert.deepEqual(
    check([...shipping, "A.Tests.1.0.0.nupkg", "A.Tests.1.0.0.snupkg"]).extra,
    ["A.Tests.1.0.0.nupkg", "A.Tests.1.0.0.snupkg"],
  );
  assert.deepEqual(
    check(shipping.filter((file) => file !== "Gloaming.A.Extra.0.4.0.snupkg")),
    { missing: ["Gloaming.A.Extra.0.4.0.snupkg"], extra: [] },
  );
  assert.deepEqual(
    check(shipping.filter((file) => !file.startsWith("Gloaming.A.Extra.")))
      .missing,
    ["Gloaming.A.Extra.0.4.0.nupkg", "Gloaming.A.Extra.0.4.0.snupkg"],
  );
  const otherVersion = check(
    shipping.map((file) => file.replace("0.4.0", "1.0.0")),
  );
  assert.equal(otherVersion.missing.length, 4);
  assert.equal(otherVersion.extra.length, 4);
  assert.deepEqual(check([]).missing, [...shipping].sort());
});
