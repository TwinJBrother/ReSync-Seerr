#!/usr/bin/env sh
# Compila sem instalar .NET (so Docker) e monta a pasta pronta para copiar para o Jellyfin.
set -eu
cd "$(dirname "$0")"

docker run --rm -v "$PWD":/src -w /src mcr.microsoft.com/dotnet/sdk:10.0 dotnet publish -c Release -o out

VER=$(sed -n 's:.*<AssemblyVersion>\(.*\)</AssemblyVersion>.*:\1:p' Jellyfin.Plugin.SeerrSync.csproj)
DEST="dist/SeerrSync_${VER}"
rm -rf "$DEST"
mkdir -p "$DEST"
cp out/Jellyfin.Plugin.SeerrSync.dll "$DEST/"
echo "Pronto: $DEST/Jellyfin.Plugin.SeerrSync.dll"
