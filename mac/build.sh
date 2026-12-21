#!/bin/bash
# Builds the native macOS app with Apple's own tools only (swiftc, lipo, codesign, ditto, hdiutil):
# no Xcode project, no packages, no Python.
#
#   mac/build.sh            developer build: build/mac/G80 Apps.app (no self-updater), then the tests
#   mac/build.sh --release  the release build: self-updater on (ENABLE_AUTO_UPDATE), universal
#                           (arm64 + x86_64), tests, then dist/G80-Apps-Installer-<version>.dmg and
#                           dist/G80-Apps-macOS.zip (the fixed name the updater downloads)
#   mac/build.sh --no-test  skip the tests
#
# The version is the repo's one version (g80installer/__init__.py __version__): every port ships under the
# same tag. Texts come from spec/texts.json and the default source key from g80installer/keys/default.pub.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/.." && pwd)
cd "$repo"

RELEASE=0
TEST=1
for a in "$@"; do
    case "$a" in
        --release) RELEASE=1 ;;
        --no-test) TEST=0 ;;
        *) echo "usage: mac/build.sh [--release] [--no-test]" >&2; exit 2 ;;
    esac
done

VERSION=$(sed -n 's/^__version__ = "\([^"]*\)".*/\1/p' g80installer/__init__.py)
[ -n "$VERSION" ] || { echo "no __version__ in g80installer/__init__.py" >&2; exit 1; }
MIN_OS=11.0
OUT=build/mac
APP="$OUT/G80 Apps.app"
mkdir -p "$OUT"

FLAGS=(-swift-version 5 -O -whole-module-optimization)
if [ "$RELEASE" = 1 ]; then
    FLAGS+=(-D ENABLE_AUTO_UPDATE)
    ARCHS=(arm64 x86_64)
else
    ARCHS=("$(uname -m)")
fi

echo "== G80 Apps for macOS $VERSION ($([ "$RELEASE" = 1 ] && echo release || echo developer) build: ${ARCHS[*]})"
bins=()
for arch in "${ARCHS[@]}"; do
    swiftc "${FLAGS[@]}" -target "$arch-apple-macos$MIN_OS" -module-name G80Apps \
        mac/Sources/Core/*.swift mac/Sources/App/*.swift -o "$OUT/G80Apps-$arch"
    bins+=("$OUT/G80Apps-$arch")
done

rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
lipo -create "${bins[@]}" -output "$APP/Contents/MacOS/G80 Apps"
rm -f "${bins[@]}"
cp spec/texts.json "$APP/Contents/Resources/texts.json"
cp g80installer/keys/default.pub "$APP/Contents/Resources/default.pub"
cp mac/Resources/AppIcon.icns "$APP/Contents/Resources/AppIcon.icns"
sed -e "s/@VERSION@/$VERSION/g" -e "s/@MIN_OS@/$MIN_OS/g" mac/Resources/Info.plist.in > "$APP/Contents/Info.plist"
plutil -lint "$APP/Contents/Info.plist" >/dev/null
printf 'APPL????' > "$APP/Contents/PkgInfo"
# ad-hoc signature: Apple Silicon runs nothing unsigned; no paid certificate (see docs/cant-open.md)
codesign --force --sign - --timestamp=none "$APP"
codesign --verify --strict "$APP"
echo "built $APP ($(du -sh "$APP" | cut -f1), $(lipo -archs "$APP/Contents/MacOS/G80 Apps"))"

if [ "$TEST" = 1 ]; then
    echo "== tests"
    swiftc -swift-version 5 -module-name G80Tests -target "$(uname -m)-apple-macos$MIN_OS" \
        mac/Sources/Core/*.swift mac/Tests/*.swift -o "$OUT/g80mac-tests"
    "$OUT/g80mac-tests" --repo "$repo" --app "$APP"
fi

if [ "$RELEASE" = 1 ]; then
    mkdir -p dist
    ZIP=dist/G80-Apps-macOS.zip
    DMG="dist/G80-Apps-Installer-$VERSION.dmg"
    rm -f "$ZIP" "$DMG"
    ditto -c -k --keepParent "$APP" "$ZIP"
    stage=$(mktemp -d "${TMPDIR:-/tmp}/g80dmg.XXXXXX")
    trap 'rm -rf "$stage"' EXIT
    ditto "$APP" "$stage/G80 Apps.app"
    ln -s /Applications "$stage/Applications"
    # the window people see: the app, an arrow, Applications (mac/tools/make_dmg_layout.sh made both files;
    # the DS_Store finds the background through the volume name, so keep "G80 Apps Installer")
    mkdir -p "$stage/.background"
    cp mac/Resources/dmg/background.tiff "$stage/.background/background.tiff"
    cp mac/Resources/dmg/DS_Store "$stage/.DS_Store"
    hdiutil create -quiet -volname "G80 Apps Installer" -srcfolder "$stage" -ov -format UDZO "$DMG"
    shasum -a 256 "$ZIP" "$DMG"
fi
