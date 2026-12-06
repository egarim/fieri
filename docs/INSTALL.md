# Install Fieri as a .NET tool (local packages)

T-FIE-25. Fieri.Cli and Fieri.Mcp are packaged as .NET tools. The CLI installs as the command
`fieri` and the MCP adapter installs as `fieri-mcp`. Packages are built into `./artifacts` and
installed from that local folder; nothing is pushed to nuget.org or any other feed.

The tool packages depend on `Fieri.Core` and `Fieri.Compiler`, so `scripts/pack.sh` packs those
into the same folder and `dotnet tool install` can restore them locally.

## Build the packages

From the repository root:

```sh
bash scripts/pack.sh
```

The script exits 0 and leaves `Fieri.Cli.<version>.nupkg` and `Fieri.Mcp.<version>.nupkg` in
`./artifacts`, together with the packages they depend on.

## Install from the local folder

Choose a folder for the tool executables and point `dotnet tool install` at `./artifacts`:

```sh
dotnet tool install Fieri.Cli --add-source ./artifacts --tool-path ./tools --ignore-failed-sources
dotnet tool install Fieri.Mcp  --add-source ./artifacts --tool-path ./tools --ignore-failed-sources
```

The `--tool-path` option keeps the tools in a folder of your choice instead of the default global
tool location. On Unix, add that folder to `PATH` (or call `./tools/fieri` directly).
`--ignore-failed-sources` lets the install use the local folder and the NuGet package cache when a
remote feed (such as nuget.org) is unreachable; run `dotnet restore Fieri.slnx` first so the
packages Fieri.Compiler references are already in the cache.

Check the installed CLI:

```sh
./tools/fieri --version
```

Run the MCP adapter over stdin/stdout with a policy fixed at startup:

```sh
./tools/fieri-mcp --policy examples/echo-policy.json
```

Nothing here is published: the packages stay on your machine, and installing them needs no remote
feed beyond the NuGet packages `Fieri.Compiler` already references.

## Removing the tools

```sh
dotnet tool uninstall Fieri.Cli --tool-path ./tools
dotnet tool uninstall Fieri.Mcp  --tool-path ./tools
```

The repository is licensed AGPL-3.0-only. Created by Jose Manuel Ojeda (creator and principal
architect); AI-assisted contributions are attributed as such.
