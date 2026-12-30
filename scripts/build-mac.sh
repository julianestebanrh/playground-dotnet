#!/usr/bin/env bash
# Builds "Playground .NET.app" for macOS (self-contained: no .NET runtime needed to launch the app).
# Usage: scripts/build-mac.sh [osx-arm64|osx-x64]   (default: this machine's architecture)
# VERSION stamps the app and the bundle (releases pass the tag without its "v"; default 1.0.0).
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
rid="${1:-}"
if [ -z "$rid" ]; then [ "$(uname -m)" = "arm64" ] && rid=osx-arm64 || rid=osx-x64; fi
version="${VERSION:-1.0.0}"
out="$root/dist/$rid"
app="$out/Playground .NET.app"

rm -rf "$out"; mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
echo "▸ Publishing ${rid}…"
dotnet publish "$root/src/Playground.App" -c Release -r "$rid" --self-contained true \
  -p:PublishReadyToRun=true -p:DebugType=none -p:DebugSymbols=false -p:Version="$version" -o "$app/Contents/MacOS" -v q -nologo

cat > "$app/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleName</key><string>Playground .NET</string>
  <key>CFBundleDisplayName</key><string>Playground .NET</string>
  <key>CFBundleIdentifier</key><string>dev.playground.dotnet</string>
  <key>CFBundleExecutable</key><string>PlaygroundDotNet</string>
  <key>CFBundleIconFile</key><string>icon</string>
  <key>CFBundleVersion</key><string>$version</string>
  <key>CFBundleShortVersionString</key><string>$version</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>LSMinimumSystemVersion</key><string>12.0</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>LSApplicationCategoryType</key><string>public.app-category.developer-tools</string>
</dict></plist>
PLIST

cp "$root/src/Playground.App/Assets/icon.icns" "$app/Contents/Resources/icon.icns"
chmod +x "$app/Contents/MacOS/PlaygroundDotNet"
# Ad-hoc signature so Gatekeeper does not treat the bundle as damaged on Apple Silicon.
codesign --force --deep --sign - "$app" >/dev/null 2>&1 || echo "  (codesign skipped)"
# A disk image with LZMA (ULMO) is about a quarter smaller than a zip of the same bundle.
# The staging folder adds the /Applications link, so installing is one drag.
stage="$out/dmg"; dmg="$out/PlaygroundDotNet-$rid.dmg"
mkdir -p "$stage"; ditto "$app" "$stage/Playground .NET.app"; ln -s /Applications "$stage/Applications"
# It can fail with "Resource busy" on hosted runners, so it gets three attempts (-ov replaces a partial image).
for attempt in 1 2 3; do
  hdiutil create -quiet -ov -format ULMO -fs HFS+ -volname "Playground .NET" -srcfolder "$stage" "$dmg" && break
  if [ "$attempt" = 3 ]; then echo "hdiutil failed $attempt times" >&2; exit 1; fi
  echo "  (hdiutil failed, trying again)"; sleep 5
done
rm -rf "$stage"
echo "✔ $app"
echo "✔ $dmg"
