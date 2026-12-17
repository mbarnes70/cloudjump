#!/usr/bin/env bash
# Local CI for CloudJump: build the solution, then run every test project.
# Usage: scripts/ci-local.sh   (run from anywhere)
set -euo pipefail
cd "$(dirname "$0")/.."
export PATH="$PATH:/c/Program Files/dotnet"

echo "=== Building CloudJump.slnx (Release) ==="
dotnet build CloudJump.slnx -c Release --nologo

shopt -s nullglob
projs=(tests/*/*.csproj)
if [ ${#projs[@]} -eq 0 ]; then
  echo "No test projects found yet."
  exit 0
fi
for p in "${projs[@]}"; do
  echo "=== Testing $p ==="
  dotnet test "$p" -c Release --no-build --nologo
done
echo "=== Local CI complete ==="