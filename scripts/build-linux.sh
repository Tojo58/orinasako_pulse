#!/usr/bin/env bash
# Construit les .exe Windows Pulse depuis Linux (même séquence que .github/workflows/ci.yml).
# Sortie : artifacts/release/OrinasakoPulse-Setup-<version>-win-x64.exe (non signé ; la signature SignPath suit).
set -euo pipefail
cd "$(dirname "$0")/.."
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props | head -1)
[[ "$version" =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ ]] || { echo "Version invalide : $version" >&2; exit 1; }

rm -rf artifacts/package artifacts/release
dotnet publish src/Orinasako.Pulse.Service/Orinasako.Pulse.Service.csproj -c Release -r win-x64 --self-contained true -o artifacts/package/payload
dotnet publish src/Orinasako.Pulse.Cli/Orinasako.Pulse.Cli.csproj -c Release -r win-x64 --self-contained true -o artifacts/package/payload
dotnet publish src/Orinasako.Pulse.Installer/Orinasako.Pulse.Installer.csproj -c Release -r win-x64 --self-contained true -o artifacts/package/installer

find artifacts/package -name '*.pdb' -delete
cp LICENSE artifacts/package/payload/OrinasakoPulse-LICENSE.txt

makensis "-DAPP_VERSION=$version" scripts/package.nsi
mkdir -p artifacts/release
mv "OrinasakoPulse-Setup-$version-win-x64.exe" artifacts/release/
echo "OK : artifacts/release/OrinasakoPulse-Setup-$version-win-x64.exe"
