#!/usr/bin/env bash
# Build the provider independently of Core and any existing local builds.
set -euo pipefail
cd "$(dirname "$0")/.."
[[ $(uname -sm) == 'Linux x86_64' ]] || { echo 'Packaging requires Linux x86-64.' >&2; exit 1; }
stage=$(mktemp -d)
trap 'rm -rf -- "$stage"' EXIT

out="$stage/providers/csharp"
# Keep the managed entry assembly CPU-neutral like the SDK's Roslyn references.
dotnet publish src/Xray.CSharp.csproj -c Release -r linux-x64 --self-contained \
  -p:PlatformTarget=AnyCPU -p:DebugType=None -o "$out"
test -s "$out/framework-refs/System.Runtime.dll"
test -s "$out/framework-refs/Microsoft.AspNetCore.dll"
install -m 755 scripts/xray-provider-csharp "$stage/providers/xray-provider-csharp"

mkdir -p dist
archive=xray-csharp-linux-x64.tar.gz
tar -czf "dist/$archive" -C "$stage" providers
(cd dist && sha256sum "$archive" > "$archive.sha256")
