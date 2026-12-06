#!/usr/bin/env bash
# T-FIE-25: build the Fieri .NET tool packages into ./artifacts.
# Usage, from any directory: bash scripts/pack.sh
# This script packs locally only. It never publishes a package to any feed.
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"

artifacts="$repo_root/artifacts"
rm -rf "$artifacts"
mkdir -p "$artifacts"

pack() {
    echo "==> dotnet pack $1 -c Release -o artifacts"
    # -m:1 keeps the pack builds on a single MSBuild node, matching scripts/verify.sh's plain
    # dotnet invocations without depending on node-to-node sockets.
    dotnet pack "$1" -c Release -o "$artifacts" -m:1 --nologo
}

# The two tools reference Fieri.Core and Fieri.Compiler, so those packages are packed beside
# them: `dotnet tool install --add-source ./artifacts` then restores everything from this folder.
pack src/Fieri.Core/Fieri.Core.csproj
pack src/Fieri.Compiler/Fieri.Compiler.csproj
pack src/Fieri.Cli/Fieri.Cli.csproj
pack src/Fieri.Mcp/Fieri.Mcp.csproj
