#!/bin/sh
# Builds the plugin with the .NET SDK in Docker and makes dist/ai-subtitle-translator_VERSION.zip (dll + meta.json).
set -e
cd "$(dirname "$0")"
VERSION=${1:-0.1.0.0}
docker run --rm -v "$PWD":/src -v "$PWD/.nuget":/root/.nuget -w /src/Jellyfin.Plugin.SubtitleTranslator mcr.microsoft.com/dotnet/sdk:10.0 \
  dotnet build -c Release -v q -nologo -p:AssemblyVersion=$VERSION -p:FileVersion=$VERSION
rm -rf dist/pkg && mkdir -p dist/pkg
cp Jellyfin.Plugin.SubtitleTranslator/bin/Release/net10.0/Jellyfin.Plugin.SubtitleTranslator.dll dist/pkg/
cat > dist/pkg/meta.json <<META
{
  "category": "Subtitles",
  "changelog": "",
  "description": "Translates existing subtitles (e.g. Korean) into English or German with a language model, in readable quality.",
  "guid": "d851c79b-9e0d-4c92-b016-4504924ce753",
  "name": "AI Subtitle Translator",
  "overview": "AI translation of existing subtitles",
  "owner": "Niwu34",
  "targetAbi": "12.1.0.0",
  "timestamp": "$(date -u +%Y-%m-%dT%H:%M:%SZ)",
  "version": "$VERSION",
  "status": "Active",
  "autoUpdate": false,
  "assemblies": []
}
META
(cd dist/pkg && python3 -c "import zipfile,sys; z=zipfile.ZipFile('../ai-subtitle-translator_$VERSION.zip','w',zipfile.ZIP_DEFLATED); [z.write(f) for f in ('Jellyfin.Plugin.SubtitleTranslator.dll','meta.json')]")
md5sum dist/ai-subtitle-translator_$VERSION.zip
