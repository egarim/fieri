#!/usr/bin/env bash
# Restore, build and test Fieri.slnx, then report the SDK, OS, architecture and commit.
# Usage, from the repository root: bash scripts/verify.sh
# Exits nonzero as soon as restore, build or test fails.
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"

run() {
    echo "==> $*"
    "$@"
}

run dotnet restore Fieri.slnx
run dotnet build Fieri.slnx -c Release --no-restore
run dotnet test Fieri.slnx -c Release --no-build

os_name="$(uname -s)"
case "$os_name" in
    MINGW*|MSYS*|CYGWIN*|Windows_NT) os_name="Windows" ;;
esac

echo
echo "SDK: $(dotnet --version)"
echo "OS: $os_name"
echo "Architecture: $(uname -m)"
echo "Commit: $(git rev-parse --short HEAD)"
