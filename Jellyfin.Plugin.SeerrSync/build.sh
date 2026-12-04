#!/usr/bin/env sh
# Builds without installing .NET (Docker only) and creates a folder ready to copy into Jellyfin.
set -eu
cd "$(dirname "$0")"

docker run --rm -v "$PWD":/src -w /src mcr.microsoft.com/dotnet/sdk:10.0 dotnet publish -c Release -o out

VER=$(sed -n 's:.*<AssemblyVersion>\(.*\)</AssemblyVersion>.*:\1:p' Jellyfin.Plugin.SeerrSync.csproj)
DEST="dist/SeerrSync_${VER}"
rm -rf "$DEST"
mkdir -p "$DEST"
cp out/Jellyfin.Plugin.SeerrSync.dll "$DEST/"
echo "Ready: $DEST/Jellyfin.Plugin.SeerrSync.dll"
