#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(cd "${SCRIPT_DIR}/../.." && pwd)"
BIN_PATH="${ROOT_DIR}/Release-Build/linux-x64/LinkDesk"
PKG_NAME="linkdesk"
VERSION="1.0.0"
ARCH="amd64"
STAGE_DIR="${ROOT_DIR}/Release-Build/deb-staging"
OUT_DEB="${ROOT_DIR}/Release-Build/${PKG_NAME}_${VERSION}_${ARCH}.deb"

if [[ ! -f "${BIN_PATH}" ]]; then
    echo "Binary not found at ${BIN_PATH}. Publishing linux-x64 binary first..."
    dotnet publish "${ROOT_DIR}/LinkDesk/LinkDesk.csproj" \
        -c Release \
        -r linux-x64 \
        --self-contained true \
        -p:PublishSingleFile=true \
        -p:IncludeNativeLibrariesForSelfExtract=true \
        -p:EnableCompressionInSingleFile=true \
        -p:DebugType=none \
        -p:DebugSymbols=false \
        -o "${ROOT_DIR}/Release-Build/linux-x64"
    chmod +x "${BIN_PATH}"
fi

rm -rf "${STAGE_DIR}"
mkdir -p "${STAGE_DIR}/DEBIAN"
mkdir -p "${STAGE_DIR}/usr/bin"
mkdir -p "${STAGE_DIR}/usr/share/applications"
mkdir -p "${STAGE_DIR}/usr/share/icons/hicolor/scalable/apps"

# Copy self-contained single-file binary
cp "${BIN_PATH}" "${STAGE_DIR}/usr/bin/linkdesk"
chmod 0755 "${STAGE_DIR}/usr/bin/linkdesk"

# Desktop entry for Applications menu
cat > "${STAGE_DIR}/usr/share/applications/linkdesk.desktop" <<'EOF'
[Desktop Entry]
Name=LinkDesk
Comment=Cross-Device Input & Native File Bridge (Windows & Linux)
Exec=/usr/bin/linkdesk
Icon=linkdesk
Terminal=false
Type=Application
Categories=Utility;Network;
StartupNotify=true
EOF

# Scalable SVG icon
cat > "${STAGE_DIR}/usr/share/icons/hicolor/scalable/apps/linkdesk.svg" <<'EOF'
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64">
  <rect width="64" height="64" rx="14" fill="#1E1E2E"/>
  <rect x="6" y="6" width="52" height="52" rx="10" fill="none" stroke="#89B4FA" stroke-width="3"/>
  <rect x="14" y="20" width="14" height="24" rx="3" fill="#A6E3A1"/>
  <rect x="36" y="20" width="14" height="24" rx="3" fill="#A6E3A1"/>
  <rect x="26" y="29" width="12" height="6" rx="2" fill="#89B4FA"/>
</svg>
EOF

# Debian control metadata
cat > "${STAGE_DIR}/DEBIAN/control" <<EOF
Package: ${PKG_NAME}
Version: ${VERSION}
Section: utils
Priority: optional
Architecture: ${ARCH}
Maintainer: Warriordude
Depends: libx11-6, libxext6, libxtst6, libxfixes3, libfontconfig1, xclip, wl-clipboard
Description: Cross-Device Input and Native File Bridge
 LinkDesk lets one mouse and keyboard seamlessly control two machines
 (Windows or Linux) over an AES-256-GCM encrypted connection, with
 clipboard sync, chunked file transfer, and native drag-and-drop.
EOF

# Post-install script
cat > "${STAGE_DIR}/DEBIAN/postinst" <<'EOF'
#!/usr/bin/env bash
set -e
if command -v update-desktop-database >/dev/null 2>&1; then
    update-desktop-database /usr/share/applications || true
fi
echo ""
echo "LinkDesk installed! On Linux, ensure your user has access to /dev/input and /dev/uinput:"
echo "  sudo usermod -aG input \$USER"
echo "  (Log out and back in after adding yourself to the 'input' group.)"
echo ""
EOF
chmod 0755 "${STAGE_DIR}/DEBIAN/postinst"

dpkg-deb --build --root-owner-group "${STAGE_DIR}" "${OUT_DEB}"
rm -rf "${STAGE_DIR}"

echo ""
echo "Debian package created at:"
echo "  ${OUT_DEB}"
echo "Install with:"
echo "  sudo apt install ./Release-Build/${PKG_NAME}_${VERSION}_${ARCH}.deb"
