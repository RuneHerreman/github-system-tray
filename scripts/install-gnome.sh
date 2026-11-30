#!/usr/bin/env bash
# Builds the ghtray helper and installs the GhTray GNOME Shell extension for the current user.
# Run it again after a "git pull" to update.
set -euo pipefail
cd "$(dirname "$0")/.."

UUID="ghtray@runeherreman.github.io"

case "$(uname -m)" in
  x86_64) RID=linux-x64 ;;
  aarch64 | arm64) RID=linux-arm64 ;;
  *) echo "This CPU type is not supported: $(uname -m)" >&2; exit 1 ;;
esac

if ! command -v dotnet >/dev/null 2>&1; then
  echo "The .NET SDK is not installed. See the README (Linux / GNOME, step 2)." >&2
  exit 1
fi
if ! command -v gh >/dev/null 2>&1; then
  echo "Warning: the GitHub CLI (gh) is not installed. GhTray uses it to sign in to GitHub." >&2
fi

echo "Building the ghtray helper ($RID)…"
dotnet publish src/GhTray.Cli/GhTray.Cli.csproj -c Release -r "$RID" --self-contained \
  -p:PublishSingleFile=true -o "build/$RID" --nologo -v quiet

DEST="${XDG_DATA_HOME:-$HOME/.local/share}/gnome-shell/extensions/$UUID"
mkdir -p "$DEST/bin"
cp gnome/"$UUID"/*.js gnome/"$UUID"/metadata.json gnome/"$UUID"/stylesheet.css "$DEST/"
cp "build/$RID/ghtray" "$DEST/bin/ghtray"
chmod +x "$DEST/bin/ghtray"
echo "Installed to $DEST"

if gnome-extensions info "$UUID" >/dev/null 2>&1; then
  gnome-extensions enable "$UUID"
  echo "Enabled. If the top bar does not show GhTray yet, log out and log in again."
else
  echo
  echo "GNOME Shell loads new extensions at login. Do this now:"
  echo "  1. Log out and log in again."
  echo "  2. Run: gnome-extensions enable $UUID"
fi
