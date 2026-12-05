#!/bin/bash
# Builds a self-contained single-file Lumi wrapped as an AppImage, plus a .deb and .rpm when nfpm is installed.
# LUMI_ARCH picks the CPU, by default the build machine's own:
#   x64   -> dist/Lumi-x86_64.AppImage, dist/Lumi-<ver>-amd64.deb, dist/Lumi-<ver>-x86_64.rpm
#   arm64 -> dist/Lumi-aarch64.AppImage, dist/Lumi-<ver>-arm64.deb, dist/Lumi-<ver>-aarch64.rpm
set -euo pipefail
cd "$(dirname "$0")/.."
VERSION=${APP_VERSION:-0.0.0}

case "$(uname -m)" in
  aarch64|arm64) HOST_ARCH=arm64 ;;
  *) HOST_ARCH=x64 ;;
esac
LUMI_ARCH=${LUMI_ARCH:-$HOST_ARCH}
case "$LUMI_ARCH" in
  x64)   RID=linux-x64;   APPIMAGE_ARCH=x86_64;  DEB_ARCH=amd64; RPM_ARCH=x86_64 ;;
  arm64) RID=linux-arm64; APPIMAGE_ARCH=aarch64; DEB_ARCH=arm64; RPM_ARCH=aarch64 ;;
  *) echo "LUMI_ARCH must be x64 or arm64, not $LUMI_ARCH" >&2; exit 1 ;;
esac
# appimagetool runs on the build machine, so its binary follows HOST_ARCH, not LUMI_ARCH.
APPIMAGETOOL_VERSION=1.9.1
case "$HOST_ARCH" in
  x64)   TOOL_ARCH=x86_64;  EXPECTED_APPIMAGE_SHA="ed4ce84f0d9caff66f50bcca6ff6f35aae54ce8135408b3fa33abfc3cb384eb0" ;;
  arm64) TOOL_ARCH=aarch64; EXPECTED_APPIMAGE_SHA="f0837e7448a0c1e4e650a93bb3e85802546e60654ef287576f46c71c126a9158" ;;
  *) echo "HOST_ARCH must be x64 or arm64, not $HOST_ARCH" >&2; exit 1 ;;
esac

rm -rf dist/linux
dotnet publish linux/Lumi/Lumi.csproj -c Release -r "$RID" --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true \
  -p:Version="$VERSION" -o dist/linux

APPDIR=dist/Lumi.AppDir
rm -rf "$APPDIR"
mkdir -p "$APPDIR/usr/bin"
cp dist/linux/lumi "$APPDIR/usr/bin/lumi"
cp linux/appimage/AppRun linux/appimage/lumi.desktop "$APPDIR/"
cp docs/brand/avatar.png "$APPDIR/lumi.png"

# appimagetool has to run on the build machine; ARCH tells it which runtime to put in front of the image.
# The hash is checked every run, so a tampered or truncated cache never executes.
TOOL=dist/appimagetool-$APPIMAGETOOL_VERSION-$TOOL_ARCH
if [ ! -f "$TOOL" ]; then
  curl -fsSL -o "$TOOL" "https://github.com/AppImage/appimagetool/releases/download/$APPIMAGETOOL_VERSION/appimagetool-$TOOL_ARCH.AppImage"
fi
echo "$EXPECTED_APPIMAGE_SHA  $TOOL" | sha256sum -c -
chmod +x "$TOOL"
ARCH=$APPIMAGE_ARCH "$TOOL" --appimage-extract-and-run "$APPDIR" "dist/Lumi-$APPIMAGE_ARCH.AppImage"
echo "Built dist/Lumi-$APPIMAGE_ARCH.AppImage"

# .deb and .rpm of the same build, when nfpm is installed (CI installs it).
if command -v nfpm >/dev/null; then
  export APP_VERSION=$VERSION
  export NFPM_ARCH=$DEB_ARCH
  nfpm package -f packaging/linux/nfpm.yaml -p deb -t "dist/Lumi-${VERSION}-${DEB_ARCH}.deb"
  nfpm package -f packaging/linux/nfpm.yaml -p rpm -t "dist/Lumi-${VERSION}-${RPM_ARCH}.rpm"
  echo "Built dist/Lumi-${VERSION}-${DEB_ARCH}.deb and dist/Lumi-${VERSION}-${RPM_ARCH}.rpm"
fi
