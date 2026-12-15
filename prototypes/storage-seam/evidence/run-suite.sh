#!/usr/bin/env bash
# Runs one database suite of the storage-seam prototype and records its report, containers and memory.
set -u
db="$1"
case "$db" in
  sqlserver) project=Seam.SqlServer.Tests ;;
  postgres) project=Seam.Postgres.Tests ;;
  sqlite) project=Seam.Sqlite.Tests ;;
esac
out=~/.hermes/cache/scratch/t_528adb68
root=$out/proto/prototypes/storage-seam
export PATH=$HOME/.dotnet:$PATH
export DOCKER_HOST=unix:///run/user/$(id -u)/podman/podman.sock TESTCONTAINERS_RYUK_DISABLED=true
export SEAM_SQLITE_DIR=$out/sqlite SEAM_REPORT=$out/report-$db.txt
mkdir -p "$SEAM_SQLITE_DIR"
rm -f "$SEAM_REPORT" "$out/mem-$db.txt"
start=$(date +%s)
( while sleep 2; do podman stats --no-stream --format '{{.ID}} {{.MemUsage}}' 2>/dev/null >> "$out/mem-$db.txt"; done ) &
monitor=$!
cd "$root/$project" && timeout 600 dotnet test --no-build > "$out/test-$db.log" 2>&1
status=$?
kill $monitor
echo "exit=$status"
grep -E '^failed|Exception :|total:|failed:|succeeded:|duration:' "$out/test-$db.log" | head -40
echo "containers started:"
podman events --since "$start" --until 0s --filter event=start --format '{{.ID}} {{.Image}}'
echo "peak memory samples:"
for id in $(podman events --since "$start" --until 0s --filter event=start --format '{{.ID}}'); do grep "^${id:0:12}" "$out/mem-$db.txt" | sort -k2 -h | tail -1; done
cat "$SEAM_REPORT"
