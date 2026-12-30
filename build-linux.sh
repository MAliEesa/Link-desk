#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

echo "Publishing LinkDesk for Linux (self-contained, single-file, linux-x64)..."
dotnet publish "${SCRIPT_DIR}/LinkDesk/LinkDesk.csproj" \
    -c Release \
    -r linux-x64 \
    --self-contained true \
    -p:PublishSingleFile=true \
    -p:IncludeNativeLibrariesForSelfExtract=true \
    -p:EnableCompressionInSingleFile=true \
    -p:DebugType=none \
    -p:DebugSymbols=false \
    -o "${SCRIPT_DIR}/Release-Build/linux-x64"

chmod +x "${SCRIPT_DIR}/Release-Build/linux-x64/LinkDesk"

echo ""
echo "Build succeeded! Single binary created at:"
echo "  ${SCRIPT_DIR}/Release-Build/linux-x64/LinkDesk"
echo ""
echo "To package as a .deb installer, run:"
echo "  ./installer/linux/build-deb.sh"
