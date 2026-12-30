#!/usr/bin/env bash
# The optional destination is a provider directory shared with other languages.
set -euo pipefail
root=$(cd -- "$(dirname -- "$0")" && pwd)
if (($# > 1)); then echo 'Usage: ./build.sh [PROVIDER_DIR]' >&2; exit 2; fi
out=${1:-"$root/build/providers"}
mkdir -p -- "$out"
out=$(cd -- "$out" && pwd)
cd "$root"
dotnet publish src/Xray.CSharp.csproj --configuration Release \
  --no-self-contained -p:UseAppHost=false --output "$out/csharp"
install -m 755 scripts/xray-provider-csharp "$out/xray-provider-csharp"
