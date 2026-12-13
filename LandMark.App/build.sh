#!/bin/bash
# LandMark for macOS: builds dist/LandMark.app and dist/LandMark-<version>.dmg, then the Linux release
# (output/linux/LandMark-<version>-linux-x64.tar.gz) from the same source.
# The app gets a free ad-hoc signature (no Apple account). After installing a new build, remove LandMark
# from System Settings > Privacy & Security > Accessibility and add it again: macOS treats each ad-hoc
# build as a different app.
set -euo pipefail
cd "$(dirname "$0")"

echo
echo " LandMark - Bookmark your clients. Land at zero every launch."
echo " -----------------------------------------------------------"
echo

if ! command -v dotnet >/dev/null || ! dotnet --list-sdks | grep -q '^1[0-9]\.'; then
  echo "The .NET 10 SDK wasn't found. Install it with:  brew install --cask dotnet-sdk"
  exit 1
fi

VERSION=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' LandMark.App.csproj | head -1)
SHORT=${VERSION%%-*}
RID=osx-arm64
echo "Version $VERSION ($RID)"
echo

PUBLISH=publish/$RID
APP=dist/LandMark.app
rm -rf "$PUBLISH" "$APP"
mkdir -p dist

echo "Building..."
dotnet publish LandMark.App.csproj -f net10.0 -c Release -r $RID --self-contained true -o "$PUBLISH" -nologo -v quiet

echo "Making LandMark.app..."
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp -R "$PUBLISH"/. "$APP/Contents/MacOS/"

# App icon from assets/LandMark-mac.png.
ICONSET=$(mktemp -d)/LandMark.iconset
mkdir -p "$ICONSET"
# The Mac artwork (1024 px, on Apple's icon grid) is its own file: the Windows icon fills its square edge to
# edge, which macOS 26 shrinks onto a grey tile. Redraw it with tools/icon.
SRC=../assets/LandMark-mac.png
for s in 16 32 128 256 512; do
  d=$((s * 2))
  sips -z $s $s "$SRC" --out "$ICONSET/icon_${s}x${s}.png" >/dev/null
  sips -z $d $d "$SRC" --out "$ICONSET/icon_${s}x${s}@2x.png" >/dev/null
done
# The smallest sizes (Finder lists, menus) are drawn on the pixel grid by tools/icon, so they stay crisp.
cp ../assets/LandMark-mac-16.png "$ICONSET/icon_16x16.png"
cp ../assets/LandMark-mac-32.png "$ICONSET/icon_16x16@2x.png"
cp ../assets/LandMark-mac-32.png "$ICONSET/icon_32x32.png"
iconutil -c icns "$ICONSET" -o "$APP/Contents/Resources/LandMark.icns"

cat > "$APP/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>LandMark</string>
  <key>CFBundleDisplayName</key><string>LandMark</string>
  <key>CFBundleIdentifier</key><string>io.github.jaredc01.landmark</string>
  <key>CFBundleExecutable</key><string>LandMark</string>
  <key>CFBundleIconFile</key><string>LandMark</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$SHORT</string>
  <key>CFBundleVersion</key><string>$VERSION</string>
  <key>LSMinimumSystemVersion</key><string>13.0</string>
  <key>LSApplicationCategoryType</key><string>public.app-category.utilities</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSHumanReadableCopyright</key><string>LandMark</string>
  <key>NSAudioCaptureUsageDescription</key><string>LandMark plays each EVE client through its own mix when Client audio is on in Settings.</string>
  <key>NSDocumentsFolderUsageDescription</key><string>LandMark reads EVE's game logs (Documents/EVE/logs) when Combat alerts are on in Settings.</string>
</dict>
</plist>
PLIST

echo "Signing (ad-hoc)..."
codesign --force --deep --sign - "$APP"

echo "Making the disk image..."
STAGE=$(mktemp -d)
cp -R "$APP" "$STAGE/"
ln -s /Applications "$STAGE/Applications"
DMG=dist/LandMark-$VERSION.dmg
rm -f "$DMG"
hdiutil create -volname "LandMark $VERSION" -srcfolder "$STAGE" -ov -format UDZO "$DMG" >/dev/null
rm -rf "$STAGE"

# Copy the finished files to the output folder (output/windows holds the Windows builds).
echo "Copying to output/macos..."
OUT=../output/macos
mkdir -p "$OUT"
cp -f "$DMG" "$OUT/"
rm -f "$OUT/LandMark-$VERSION.app.zip"
ditto -c -k --keepParent "$APP" "$OUT/LandMark-$VERSION.app.zip"
OUT=$(cd "$OUT" && pwd)

# Linux (KDE Plasma 6) from the same commit, packed here so the executable flags survive (a .tar.gz made on
# Windows loses them). build-linux.sh is the same script Linux users run.
./build-linux.sh --quiet

echo
echo "Done."
echo
echo "    Disk image: $OUT/LandMark-$VERSION.dmg"
echo "    App only:   $OUT/LandMark-$VERSION.app.zip"
echo "    Linux:      $(cd ../output/linux && pwd)/LandMark-$VERSION-linux-x64.tar.gz"
echo
echo "Open the disk image and drag LandMark to Applications. The first time, macOS warns that it's from an"
echo "unidentified developer: right-click LandMark and choose Open (or use Privacy & Security > Open Anyway)."
echo
