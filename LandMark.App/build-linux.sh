#!/bin/bash
# LandMark for Linux (KDE Plasma 6): builds output/linux/LandMark-<version>-linux-x64.tar.gz, the same package
# as a release: LandMark as one file, install.sh and the menu icons. Runs on Linux, and on a Mac, where
# build.sh calls it after the Mac build.
set -euo pipefail
cd "$(dirname "$0")"
if [ -f ../../../EULA-REVIEW.md ] || [ -f ../../../tools/release.py ]; then
  echo "Use a verified source export for packaging." >&2
  exit 1
fi

if [ "${1:-}" != --quiet ]; then
  echo
  echo " LandMark - Bookmark your clients. Land at zero every launch."
  echo " -----------------------------------------------------------"
  echo
fi

# Microsoft's install script puts the SDK in ~/.dotnet; prefer it, since distributions' SDKs can lag behind
# the .NET security updates LandMark requires (LandMarkMinRuntime in LandMark.App.csproj).
if [ -x "$HOME/.dotnet/dotnet" ]; then PATH=$HOME/.dotnet:$PATH; fi
if ! command -v dotnet >/dev/null || ! grep -q '^1[0-9]\.' <<<"$(dotnet --list-sdks)"; then
  echo "The .NET 10 SDK wasn't found. Install it with Microsoft's install script (no sudo; it goes in ~/.dotnet):"
  echo "    curl -fsSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 10.0"
  exit 1
fi
if ! command -v python3 >/dev/null; then
  echo "python3 wasn't found (it unpacks the menu icons). Install it from your distribution's packages."
  exit 1
fi

VERSION=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' LandMark.App.csproj | head -1)
if [ -z "$VERSION" ]; then
  echo "No version found in LandMark.App.csproj." >&2
  exit 1
fi
RID=linux-x64
NAME=LandMark-$VERSION-$RID
echo "Building for Linux: version $VERSION ($RID)"
OUT=../output/linux
# Never leave an older package of this version where a failed build could be mistaken for it.
rm -f "$OUT/$NAME.build.txt" "$OUT/$NAME.tar.gz"
# The source this build comes from, for the build record (before anything is built).
SOURCE=$(python3 build-record.py source ..)

PUBLISH=publish/$RID
rm -rf "${PUBLISH:?}"
dotnet publish LandMark.App.csproj -f net10.0 -c Release -r $RID --self-contained true -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true \
  -p:DebugType=None -p:DebugSymbols=false -o "$PUBLISH" -nologo -v quiet

TMP=$(mktemp -d)
PARTIAL=
trap 'rm -rf "$TMP"; [ -z "$PARTIAL" ] || rm -f "$PARTIAL"' EXIT
STAGE=$TMP/$NAME
mkdir -p "$STAGE/icons"
install -m 755 "$PUBLISH/LandMark" "$STAGE/LandMark"
# SoundTouch (pitch for client audio, LGPL 2.1) stays a separate, replaceable library beside LandMark.
if [ ! -f "$PUBLISH/libSoundTouchDLL.so" ]; then
  echo "libSoundTouchDLL.so is missing from the build (see native/soundtouch)." >&2
  exit 1
fi
install -m 644 "$PUBLISH/libSoundTouchDLL.so" "$STAGE/libSoundTouchDLL.so"
mkdir -p "$STAGE/licenses"
install -m 644 ../native/soundtouch/COPYING.TXT "$STAGE/licenses/SoundTouch-COPYING.txt"
install -m 644 ../native/soundtouch/README.md "$STAGE/licenses/SoundTouch-README.md"
install -m 755 ../installer/linux/install.sh "$STAGE/install.sh"
for doc in README.md CHANGELOG.md; do
  if [ -f "../release-docs/$doc" ]; then install -m 644 "../release-docs/$doc" "$STAGE/$doc"; fi
done
# Menu and notification icons: the PNGs inside the Windows .ico, drawn by tools/icon.
python3 - ../assets/LandMark.ico "$STAGE/icons" <<'PYEOF'
import struct, sys
ico, out = sys.argv[1], sys.argv[2]
d = open(ico, 'rb').read()
sizes = {16, 24, 32, 48, 64, 128, 256}
found = set()
for i in range(struct.unpack('<H', d[4:6])[0]):
    w, h, _, _, _, _, size, off = struct.unpack('<BBBBHHII', d[6 + 16 * i:22 + 16 * i])
    n = w or 256
    if n in sizes:
        png = d[off:off + size]
        if not png.startswith(b'\x89PNG'):
            sys.exit(f'The {n} px image in LandMark.ico is not a PNG.')
        open(f'{out}/LandMark-{n}.png', 'wb').write(png)
        found.add(n)
if found != sizes:
    sys.exit('LandMark.ico is missing icon sizes: ' + ', '.join(map(str, sorted(sizes - found))))
PYEOF

mkdir -p "$OUT"
# Write beside the final name, then rename, so a failed write never leaves a partial package.
PARTIAL="$OUT/.$NAME.tar.gz.partial"
rm -f "$PARTIAL"
if grep -q bsdtar <<<"$(tar --version 2>/dev/null)"; then
  # macOS: leave out Apple's extra file data, which Linux's tar would warn about.
  COPYFILE_DISABLE=1 tar --no-mac-metadata -czf "$PARTIAL" -C "$TMP" "$NAME"
else
  tar -czf "$PARTIAL" -C "$TMP" "$NAME"
fi
mv -f "$PARTIAL" "$OUT/$NAME.tar.gz"
# The build record ties the package to its source, for a release check. Written last, like the package.
printf 'source %s\npackage %s %s\n' "$SOURCE" "$(python3 build-record.py sha "$OUT/$NAME.tar.gz")" "$NAME.tar.gz" \
  > "$OUT/.$NAME.build.txt.partial"
mv -f "$OUT/.$NAME.build.txt.partial" "$OUT/$NAME.build.txt"
OUT=$(cd "$OUT" && pwd)
echo "Linux package: $OUT/$NAME.tar.gz"
