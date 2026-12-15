#!/usr/bin/env bash
# Applies each prototype mutation, rebuilds its suite, runs the named proof, then reverts.
set -u
out=~/.hermes/cache/scratch/t_528adb68
root=$out/proto
export PATH=$HOME/.dotnet:$PATH
export DOCKER_HOST=unix:///run/user/$(id -u)/podman/podman.sock TESTCONTAINERS_RYUK_DISABLED=true
export SEAM_SQLITE_DIR=$out/sqlite
mkdir -p "$SEAM_SQLITE_DIR"
run() {
  name=$1 project=$2 method=$3
  cd "$root"
  git apply "$out/mutations/$name.patch" || { echo "$name: patch failed"; return; }
  if ! dotnet build "prototypes/storage-seam/$project" > "$out/mutations/$name.build.log" 2>&1; then
    echo "$name: BUILD FAILED"
  else
    (cd "prototypes/storage-seam/$project" && SEAM_REPORT=$out/mutations/$name.report timeout 400 dotnet test --no-build -- --filter-method "*$method" > "$out/mutations/$name.test.log" 2>&1)
    echo "$name -> $method: exit=$? $(grep -E 'total:|failed:' "$out/mutations/$name.test.log" | tr -s ' ' | tr '\n' ' ')"
    grep -m1 -E 'Assert|Exception :' "$out/mutations/$name.test.log"
  fi
  git apply -R "$out/mutations/$name.patch"
  git status --short
}
run sqlite-receipt-lock Seam.Sqlite.Tests ReceiptsSerializeConcurrentAttempts
run sqlite-processor-lock Seam.Sqlite.Tests HandlerTransactionAndOtherWriters
run sqlite-completion-fence Seam.Sqlite.Tests ExpiredLeaseIsReclaimedAndTheLateCompletionIsFenced
run postgres-receipt-lock Seam.Postgres.Tests ReceiptsSerializeConcurrentAttempts
run sqlserver-receipt-lock Seam.SqlServer.Tests ReceiptsSerializeConcurrentAttempts
cd "$root"
for p in Seam.Sqlite.Tests Seam.Postgres.Tests Seam.SqlServer.Tests; do dotnet build "prototypes/storage-seam/$p" > /dev/null 2>&1 && echo "rebuilt $p"; done
