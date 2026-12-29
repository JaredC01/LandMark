#!/bin/bash
# LandMark for Linux (KDE Plasma 6 on Wayland): installs LandMark for your account, with no sudo.
#
#   ./install.sh               install or update (asks three questions; Enter takes the default)
#   ./install.sh --yes         install or update with the defaults, without asking
#   ./install.sh --uninstall   remove LandMark (your settings in ~/.config/LandMark stay)
#
# Answers can also be given up front: --desktop / --no-desktop, --login / --no-login, --start / --no-start.
# Installs to ~/.local/share/LandMark, with a "landmark" command in ~/.local/bin and a menu entry.
set -euo pipefail

APP_ID=io.github.jaredc01.landmark
HERE=$(cd "$(dirname "$0")" && pwd)
DATA=${XDG_DATA_HOME:-$HOME/.local/share}
CONFIG=${XDG_CONFIG_HOME:-$HOME/.config}
DEST=$DATA/LandMark
BIN=$HOME/.local/bin
MENU=$DATA/applications/$APP_ID.desktop
AUTOSTART=$CONFIG/autostart/landmark.desktop
HANDOFF=$CONFIG/LandMark/installer-start-at-login
DESKTOP_DIR=$(xdg-user-dir DESKTOP 2>/dev/null || echo "$HOME/Desktop")
SHORTCUT=$DESKTOP_DIR/LandMark.desktop
ICON_SIZES="16 24 32 48 64 128 256"

MODE=install YES=0 DESKTOP="" LOGIN="" START=""
for a in "$@"; do
  case "$a" in
    --uninstall) MODE=uninstall ;;
    --yes|-y) YES=1 ;;
    --desktop) DESKTOP=y ;;   --no-desktop) DESKTOP=n ;;
    --login) LOGIN=y ;;       --no-login) LOGIN=n ;;
    --start) START=y ;;       --no-start) START=n ;;
    -h|--help) sed -n '2,9p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
    *) echo "Unknown option: $a (see --help)"; exit 1 ;;
  esac
done

echo
echo " LandMark - Bookmark your clients. Land at zero every launch."
echo " -----------------------------------------------------------"
echo

# ask "Question" default(y/n) -> prints y or n. Reads the terminal; with --yes or no terminal, takes the default.
ask() {
  local q=$1 def=$2 hint reply
  if [ "$YES" = 1 ] || ! [ -t 0 ]; then echo "$def"; return; fi
  [ "$def" = y ] && hint="[Y/n]" || hint="[y/N]"
  read -r -p "$q $hint " reply </dev/tty || reply=""
  case "${reply,,}" in
    y|yes) echo y ;;
    n|no) echo n ;;
    *) echo "$def" ;;
  esac
}

# Closes a running LandMark the normal way (it puts EVE's audio back and releases its hotkeys), then waits.
close_landmark() {
  pgrep -u "$(id -u)" -x "LandMark|landmark" >/dev/null || return 0
  echo "Closing LandMark..."
  if [ -x "$DEST/LandMark" ]; then "$DEST/LandMark" --exit >/dev/null 2>&1 || true; fi
  for _ in $(seq 1 20); do pgrep -u "$(id -u)" -x "LandMark|landmark" >/dev/null || return 0; sleep 0.5; done
  pkill -TERM -u "$(id -u)" -x "LandMark|landmark" 2>/dev/null || true
  for _ in $(seq 1 10); do pgrep -u "$(id -u)" -x "LandMark|landmark" >/dev/null || return 0; sleep 0.5; done
  echo "LandMark didn't close. Quit it from its tray icon, then run this again."
  exit 1
}

refresh_menus() {
  command -v update-desktop-database >/dev/null && update-desktop-database -q "$DATA/applications" 2>/dev/null || true
  command -v kbuildsycoca6 >/dev/null && kbuildsycoca6 --noincremental >/dev/null 2>&1 || true
}

# ───────────────────────────── Uninstall ─────────────────────────────

if [ "$MODE" = uninstall ]; then
  close_landmark
  [ -L "$BIN/landmark" ] && [ "$(readlink "$BIN/landmark")" = "$DEST/LandMark" ] && rm -f "$BIN/landmark"
  rm -f "$MENU" "$AUTOSTART" "$HANDOFF"
  [ -f "$SHORTCUT" ] && grep -q "^Icon=$APP_ID$" "$SHORTCUT" && rm -f "$SHORTCUT"
  for s in $ICON_SIZES; do rm -f "$DATA/icons/hicolor/${s}x${s}/apps/$APP_ID.png"; done
  rm -rf "${DEST:?}"
  # The libraries .NET unpacks from the single LandMark file on first start (made again if it's reinstalled).
  rm -rf "${HOME:?}/.net/LandMark"
  refresh_menus
  echo "LandMark was removed. Your settings and layouts are still in $CONFIG/LandMark;"
  echo "delete that folder too if you don't want them."
  echo
  exit 0
fi

# ───────────────────────────── Install or update ─────────────────────────────

# Check the whole package before closing or replacing anything: LandMark, SoundTouch (pitch, LGPL 2.1) and its license.
for f in LandMark libSoundTouchDLL.so licenses/SoundTouch-COPYING.txt licenses/SoundTouch-README.md; do
  if ! [ -f "$HERE/$f" ]; then
    echo "$f isn't next to this script. Run install.sh from the folder you unpacked, with every file in it."
    exit 1
  fi
done
if [ "$(uname -m)" != x86_64 ]; then
  echo "This LandMark build is for 64-bit Intel / AMD (x86_64); this computer is $(uname -m)."
  exit 1
fi
case "${XDG_CURRENT_DESKTOP:-}" in
  *KDE*) ;;
  *) echo "Note: LandMark needs KDE Plasma 6 (it places windows through KDE's window manager)."
     echo "This session reports \"${XDG_CURRENT_DESKTOP:-unknown}\"; LandMark won't be able to move windows here."
     echo ;;
esac

UPDATE=0
[ -x "$DEST/LandMark" ] && UPDATE=1
# Defaults: a desktop shortcut only if there was one; start at login unless an update finds it turned off.
DEF_DESKTOP=n; [ -f "$SHORTCUT" ] && DEF_DESKTOP=y
DEF_LOGIN=y; [ "$UPDATE" = 1 ] && ! [ -f "$AUTOSTART" ] && DEF_LOGIN=n
[ -n "$DESKTOP" ] || DESKTOP=$(ask "Create a desktop shortcut?" $DEF_DESKTOP)
[ -n "$LOGIN" ] || LOGIN=$(ask "Start LandMark when you log in?" $DEF_LOGIN)
[ -n "$START" ] || START=$(ask "Start LandMark now?" y)

# If something fails after LandMark was closed (a full disk, say), open the version that's still there again.
RUNNING=0
pgrep -u "$(id -u)" -x "LandMark|landmark" >/dev/null && RUNNING=1
trap 'code=$?; rm -rf "${DEST:?}/.new"; if [ $code -ne 0 ] && [ "$RUNNING" = 1 ] && [ "$START" = y ] && [ -x "$DEST/LandMark" ]; then setsid -f "$DEST/LandMark" >/dev/null 2>&1 </dev/null; fi' EXIT
close_landmark
[ "$UPDATE" = 1 ] && echo "Updating LandMark in $DEST..." || echo "Installing LandMark to $DEST..."
mkdir -p "$DEST" "$BIN" "$DATA/applications"
# Everything is copied beside the old version first: if that fails (a full disk, say), the old one is still whole. Then
# it's all renamed into place, which needs no more room, with LandMark itself last.
NEW=$DEST/.new
rm -rf "${DEST:?}/.new"
mkdir -p "$NEW/licenses" "$DEST/licenses"
install -m 755 "$HERE/LandMark" "$HERE/install.sh" "$NEW/"
for f in README.md CHANGELOG.md; do if [ -f "$HERE/$f" ]; then install -m 644 "$HERE/$f" "$NEW/$f"; fi; done
# SoundTouch (pitch for client audio, LGPL 2.1): a separate library beside LandMark, with its license.
install -m 644 "$HERE/libSoundTouchDLL.so" "$NEW/"
install -m 644 "$HERE/licenses/SoundTouch-COPYING.txt" "$HERE/licenses/SoundTouch-README.md" "$NEW/licenses/"
mv -f "$NEW"/licenses/* "$DEST/licenses/"
for f in README.md CHANGELOG.md libSoundTouchDLL.so install.sh LandMark; do if [ -f "$NEW/$f" ]; then mv -f "$NEW/$f" "$DEST/$f"; fi; done
rm -rf "${DEST:?}/.new"
for s in $ICON_SIZES; do
  if [ -f "$HERE/icons/LandMark-$s.png" ]; then
    mkdir -p "$DATA/icons/hicolor/${s}x${s}/apps"
    install -m 644 "$HERE/icons/LandMark-$s.png" "$DATA/icons/hicolor/${s}x${s}/apps/$APP_ID.png"
  fi
done
ln -sfn "$DEST/LandMark" "$BIN/landmark"

# Exec paths are quoted the way LandMark writes its own login entry, so the two stay identical.
EXEC="\"$DEST/LandMark\""
cat > "$MENU" <<EOF
[Desktop Entry]
Type=Application
Name=LandMark
Comment=Bookmark your clients. Land at zero every launch.
Exec=$EXEC
Icon=$APP_ID
Terminal=false
Categories=Game;Utility;
Keywords=EVE;EVE Online;multibox;monitors;
StartupWMClass=LandMark
EOF

if [ "$DESKTOP" = y ]; then
  mkdir -p "$DESKTOP_DIR"
  install -m 755 "$MENU" "$SHORTCUT"
else
  [ -f "$SHORTCUT" ] && grep -q "^Icon=$APP_ID$" "$SHORTCUT" && rm -f "$SHORTCUT"
fi

# Start at login: LandMark keeps this as a setting and rewrites its login entry when it starts, so the answer
# is also handed to it (like the Windows setup does), and the entry is written now in case it isn't started.
mkdir -p "$CONFIG/LandMark"
if [ "$LOGIN" = y ]; then
  mkdir -p "$CONFIG/autostart"
  printf '[Desktop Entry]\nType=Application\nName=LandMark\nComment=Places your EVE clients on your monitors\nExec=%s --tray\nTerminal=false\nX-GNOME-Autostart-enabled=true\n' "$EXEC" > "$AUTOSTART"
  echo 1 > "$HANDOFF"
else
  rm -f "$AUTOSTART"
  echo 0 > "$HANDOFF"
fi

refresh_menus

echo
echo "Done. LandMark is in your application menu."
case ":$PATH:" in
  *":$BIN:"*) echo "The landmark command (for --reapply and the other options) is ready in a new terminal." ;;
  *) echo "The landmark command is in $BIN, which isn't on your PATH yet; add it to use landmark from a terminal." ;;
esac
echo "To remove LandMark later: $DEST/install.sh --uninstall"
echo

if [ "$START" = y ]; then
  setsid -f "$DEST/LandMark" >/dev/null 2>&1 </dev/null
  echo "LandMark is starting."
  echo
fi
