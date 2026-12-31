export DOTNET_CLI_HOME := env_var_or_default("DOTNET_CLI_HOME", "/tmp/tbmdefense-dotnet")

# Compile against the assemblies in the selected game installation.
build:
    dotnet build TbmDefense.csproj -v:minimal

# Build the plugin and check the planned hook targets against the installed game.
test:
    dotnet run --project tools/DefenseTests/DefenseTests.csproj

# Copy the plugin into the selected game's BepInEx folder.
install: build
    #!/usr/bin/env bash
    set -euo pipefail
    game_dir="$(dotnet msbuild TbmDefense.csproj -getProperty:GameDir)"
    plugin_dir="$game_dir/BepInEx/plugins"
    if [[ ! -d "$plugin_dir" ]]; then
      printf 'Missing BepInEx plugins directory: %s\n' "$plugin_dir" >&2
      exit 1
    fi
    install -m 644 bin/TbmDefense.dll "$plugin_dir/TbmDefense.dll"
    printf '%s\n' "$plugin_dir/TbmDefense.dll"

# Inspect game assembly types, fields, method signatures, and optional IL.
inspect type method="":
    #!/usr/bin/env bash
    set -euo pipefail
    managed="$(dotnet msbuild tools/AssemblyInspector/AssemblyInspector.csproj -getProperty:GameManagedDir)"
    dotnet run --project tools/AssemblyInspector/AssemblyInspector.csproj -- "$managed/Assembly-CSharp.dll" {{quote(type)}} {{quote(method)}}
