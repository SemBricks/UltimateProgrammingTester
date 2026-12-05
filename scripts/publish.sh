#!/usr/bin/env bash
# Builds self-contained packages: customers need no .NET installed to run the app.
# Usage: scripts/publish.sh [rid ...]   (default: win-x64 linux-x64 linux-arm64)
set -euo pipefail
cd "$(dirname "$0")/.."
rids=("$@")
[ ${#rids[@]} -eq 0 ] && rids=(win-x64 linux-x64 linux-arm64)

for rid in "${rids[@]}"; do
  out="publish/$rid"
  rm -rf "$out"
  for project in src/UltimateTests.App src/UltimateTests.Cli; do
    dotnet publish "$project" -c Release -r "$rid" --self-contained true -o "$out" \
      -p:DebugType=none -p:PublishSingleFile=false --nologo -v:minimal
  done
  echo "Published $rid -> $out"
done
