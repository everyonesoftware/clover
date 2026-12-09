#!/usr/bin/env bash
set -euo pipefail
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"

dotnet="${DOTNET:-/opt/data/tools/dotnet/dotnet}"
export DOTNET_SYSTEM_GLOBALIZATION_INVARIANT="${DOTNET_SYSTEM_GLOBALIZATION_INVARIANT:-1}"
export TMPDIR="${TMPDIR:-/opt/data/cache/scratch}"
mkdir -p "$TMPDIR" "$here/validation"
for suite in Tray Update; do
  "$dotnet" run --project "$here/Clover.$suite.Tests" -c Release
done | tee "$here/validation/portable-tests.txt"
for suite in Protocol Discovery State Window; do
  "$dotnet" run --project "$here/Clover.Pairing.$suite.Tests" --configuration Release
done
"$dotnet" build "$here/Clover.Service/Clover.Service.csproj" -p:OutputType=Library -p:WindowsAppSDKSelfContained=false -p:SelfContained=false -p:PrepareForRunDependsOn=CopyFilesToOutputDirectory -warnaserror | tee "$here/validation/service-compile.txt"
node "$here/validation/inspect-artifacts.mjs" | tee "$here/validation/artifact-check.txt"
printf 'Compile and portable test evidence only. Native Windows runtime and PRI deployment still require Windows.\n'
