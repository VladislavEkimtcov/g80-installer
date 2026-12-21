#!/bin/bash
# Makes the .dmg window's look: mac/Resources/dmg/background.tiff (the arrow picture, 1x + 2x) and
# mac/Resources/dmg/DS_Store (Finder's record of the window: icon view, no toolbar, 640 x 420 inside a 448 pt
# high window (the title bar), 128 pt icons,
# the background, the app on the left and Applications on the right). mac/build.sh --release copies both
# into every .dmg, so the release build needs no Finder and no scripting (CI runs it headless).
#
#   mac/tools/make_dmg_layout.sh        run on a Mac with a screen; Finder is asked to lay the window out once
#
# Run it again only when the picture or the layout changes, and commit both files. The DS_Store finds its
# background through the volume name, so the volume name here and in mac/build.sh must stay the same.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
VOL="G80 Apps Installer"
APP="$repo/build/mac/G80 Apps.app"
out="$repo/mac/Resources/dmg"
[ -d "$APP" ] || "$repo/mac/build.sh" --no-test
[ -e "/Volumes/$VOL" ] && { echo "/Volumes/$VOL is mounted; eject it first" >&2; exit 1; }

tmp=$(mktemp -d "${TMPDIR:-/tmp}/g80dmglayout.XXXXXX")
dev=""
cleanup() { [ -n "$dev" ] && hdiutil detach -quiet "$dev" 2>/dev/null; rm -rf "$tmp"; }
trap cleanup EXIT

mkdir -p "$out"
swift "$here/dmg_background.swift" "$tmp/bg.png" 1
swift "$here/dmg_background.swift" "$tmp/bg@2x.png" 2
tiffutil -cathidpicheck "$tmp/bg.png" "$tmp/bg@2x.png" -out "$out/background.tiff" >/dev/null

stage="$tmp/stage"
mkdir -p "$stage/.background"
ditto "$APP" "$stage/G80 Apps.app"
ln -s /Applications "$stage/Applications"
cp "$out/background.tiff" "$stage/.background/background.tiff"
hdiutil create -quiet -volname "$VOL" -srcfolder "$stage" -ov -format UDRW -size 64m "$tmp/rw.dmg"
dev=$(hdiutil attach -readwrite -noverify "$tmp/rw.dmg" | awk '/Apple_HFS|Apple_APFS/ {print $1; exit}')
sleep 2

# Finder draws an icon about 45 pt below the position it is given (the label sits under it), so these are
# 45 pt above the centres in dmg_background.swift (the arrow at y 205)
osascript <<EOF
tell application "Finder"
    tell disk "$VOL"
        open
        set current view of container window to icon view
        set toolbar visible of container window to false
        set statusbar visible of container window to false
        set the bounds of container window to {200, 120, 840, 568}
        set opts to the icon view options of container window
        set arrangement of opts to not arranged
        set icon size of opts to 128
        set text size of opts to 14
        set background picture of opts to file ".background:background.tiff"
        set position of item "G80 Apps.app" of container window to {170, 160}
        set position of item "Applications" of container window to {470, 160}
        -- a Mac that shows hidden files would show .background over the title: park it outside the window
        try
            set position of item ".background" of container window to {900, 900}
        end try
        close
        open
        update without registering applications
        delay 3
        close
    end tell
end tell
EOF
# Finder writes .DS_Store in its own time; a copy taken too early has the positions but no background and
# no icon size. Wait until it holds the icon-view settings (icvp) and has stopped changing.
ds="/Volumes/$VOL/.DS_Store"; last=""
for _ in $(seq 1 60); do
    if [ -s "$ds" ] && grep -q icvp "$ds" 2>/dev/null; then
        now=$(shasum "$ds" | cut -c1-40)
        [ "$now" = "$last" ] && break
        last=$now
    fi
    sleep 1
done
grep -q icvp "$ds" || { echo "Finder did not record the icon view (no icvp in .DS_Store)" >&2; exit 1; }
sync
cp "$ds" "$out/DS_Store"
echo "wrote $out/background.tiff and $out/DS_Store ($(wc -c < "$out/DS_Store" | tr -d ' ') bytes)"
