#!/bin/bash
# LandMark for Linux, the one-line install: downloads the newest release from GitHub and runs its install.sh.
#
#   curl -fsSL https://raw.githubusercontent.com/JaredC01/LandMark/main/installer/linux/get.sh | bash
#
# Options after "bash -s --" go to install.sh, for example: ... | bash -s -- --yes
set -euo pipefail

API=https://api.github.com/repos/JaredC01/LandMark/releases/latest

echo "Looking for the newest LandMark release..."
url=$(curl -fsSL "$API" | grep -o '"browser_download_url": *"[^"]*-linux-x64\.tar\.gz"' | head -n 1 | sed 's/.*"\(http[^"]*\)"$/\1/' || true)
if [ -z "$url" ]; then
  echo "The newest LandMark release has no Linux download. See https://github.com/JaredC01/LandMark/releases" >&2
  exit 1
fi

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
echo "Downloading ${url##*/}..."
curl -fL --progress-bar "$url" -o "$tmp/landmark.tar.gz"
tar -xzf "$tmp/landmark.tar.gz" -C "$tmp"
dir=$(find "$tmp" -mindepth 1 -maxdepth 1 -type d -name 'LandMark-*' | head -n 1)
[ -n "$dir" ] && [ -x "$dir/install.sh" ] || { echo "The download doesn't contain install.sh." >&2; exit 1; }

# This script arrives through a pipe, so install.sh would see no terminal and skip its questions:
# give it the terminal when there is one.
if (exec </dev/tty) 2>/dev/null; then
  "$dir/install.sh" "$@" </dev/tty
else
  "$dir/install.sh" "$@"
fi
