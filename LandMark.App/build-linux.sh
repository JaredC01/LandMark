#!/bin/bash
# LandMark for Linux (KDE Plasma 6): builds output/linux/LandMark-<version>-linux-x64.tar.gz, the same package
# as a release: LandMark as one file, install.sh and the menu icons. Runs on Linux, and on a Mac, where
# build.sh calls it after the Mac build.
set -euo pipefail
cd "$(dirname "$0")"

if [ "${1:-}" != --quiet ]; then
  echo
  echo " LandMark - Bookmark your clients. Land at zero every launch."
  echo " -----------------------------------------------------------"
  echo
fi

# Microsoft's install script puts the SDK in ~/.dotnet; prefer it, since distributions' SDKs can lag behind
# the .NET security updates LandMark requires (LandMarkMinRuntime in LandMark.App.csproj).
if [ -x "$HOME/.dotnet/dotnet" ]; then PATH=$HOME/.dotnet:$PATH; fi
if ! command -v dotnet >/dev/null || ! dotnet --list-sdks | grep -q '^1[0-9]\.'; then
  echo "The .NET 10 SDK wasn't found. Install it with Microsoft's install script (no sudo; it goes in ~/.dotnet):"
  echo "    curl -fsSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 10.0"
  exit 1
fi
if ! command -v python3 >/dev/null; then
  echo "python3 wasn't found (it unpacks the menu icons). Install it from your distribution's packages."
  exit 1
fi

VERSION=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' LandMark.App.csproj | head -1)
RID=linux-x64
NAME=LandMark-$VERSION-$RID
echo "Building for Linux: version $VERSION ($RID)"

PUBLISH=publish/$RID
rm -rf "${PUBLISH:?}"
dotnet publish LandMark.App.csproj -f net10.0 -c Release -r $RID --self-contained true -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o "$PUBLISH" -nologo -v quiet

TMP=$(mktemp -d)
trap 'rm -rf "$TMP"' EXIT
STAGE=$TMP/$NAME
mkdir -p "$STAGE/icons"
install -m 755 "$PUBLISH/LandMark" "$STAGE/LandMark"
install -m 755 ../installer/linux/install.sh "$STAGE/install.sh"
# The private user guide and changelog, when this is the full repo (the Windows setup ships them the same way).
if [ -f ../../../docs/USER-GUIDE.md ]; then install -m 644 ../../../docs/USER-GUIDE.md "$STAGE/README.md"; fi
if [ -f ../../../docs/CHANGELOG.md ]; then install -m 644 ../../../docs/CHANGELOG.md "$STAGE/CHANGELOG.md"; fi
# Menu and notification icons: the PNGs inside the Windows .ico, drawn by tools/icon.
python3 - ../assets/LandMark.ico "$STAGE/icons" <<'PYEOF'
import struct, sys
ico, out = sys.argv[1], sys.argv[2]
d = open(ico, 'rb').read()
for i in range(struct.unpack('<H', d[4:6])[0]):
    w, h, _, _, _, _, size, off = struct.unpack('<BBBBHHII', d[6 + 16 * i:22 + 16 * i])
    n = w or 256
    if n in (16, 24, 32, 48, 64, 128, 256):
        open(f'{out}/LandMark-{n}.png', 'wb').write(d[off:off + size])
PYEOF

OUT=../output/linux
mkdir -p "$OUT"
rm -f "${OUT:?}/${NAME:?}.tar.gz"
if tar --version 2>/dev/null | grep -q bsdtar; then
  # macOS: leave out Apple's extra file data, which Linux's tar would warn about.
  COPYFILE_DISABLE=1 tar --no-mac-metadata -czf "$OUT/$NAME.tar.gz" -C "$TMP" "$NAME"
else
  tar -czf "$OUT/$NAME.tar.gz" -C "$TMP" "$NAME"
fi
OUT=$(cd "$OUT" && pwd)
echo "Linux package: $OUT/$NAME.tar.gz"
