#!/usr/bin/env sh
# Adds Ultimate Programming Tester to your application menu (current user only, no root needed).
# Run it from the folder you extracted the download into. Run it again after moving that folder.
set -eu
dir=$(cd "$(dirname "$0")" && pwd)
apps="${XDG_DATA_HOME:-$HOME/.local/share}/applications"
mkdir -p "$apps"
entry="$apps/ultimate-programming-tester.desktop"
# Paths are quoted for the Exec key; a folder name with a double quote is refused rather than mangled.
case "$dir" in *'"'*|*'\'*|*'`'*|*'$'*) echo "Please extract into a folder without quotes, backslashes, backticks or \$ in its path." >&2; exit 1 ;; esac
cat > "$entry" <<DESKTOP
[Desktop Entry]
Type=Application
Name=Ultimate Programming Tester
Comment=Compare the speed and efficiency of programming languages
Exec="$dir/UltimateProgrammingTester"
Icon=$dir/ultimate-programming-tester.png
Terminal=false
Categories=Development;
StartupWMClass=UltimateProgrammingTester
DESKTOP
chmod 644 "$entry"
command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database "$apps" >/dev/null 2>&1 || true
echo "Added to your application menu: $entry"
echo "Remove it again with: rm \"$entry\""
