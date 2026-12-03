#!/usr/bin/env bash
#
# Install the published bundle for the current user (no root needed):
#
#   ./install.sh                    # asks you to accept the license
#   ./install.sh --yes              # accept non-interactively
#   PREFIX=/opt ./install.sh        # or somewhere else
#
# Expects app/, cli/, LICENSE, voice-changer.desktop and voice-changer.svg next
# to it, which is what publish.sh / publish.ps1 produce.
#
set -euo pipefail

usage() {
  cat <<'EOF'
Usage: install.sh [--yes] [--help]

Installs Voice Changer for the current user.

  -y, --yes, --accept-license
      Accept the license without prompting (for unattended installs).
  -h, --help
      Show this help.

Environment:
  PREFIX   installation prefix (default: ~/.local)
EOF
}

assume_yes=0
for arg in "$@"; do
  case "$arg" in
    -y|--yes|--accept-license) assume_yes=1 ;;
    -h|--help) usage; exit 0 ;;
    *) echo "error: unknown option '$arg'" >&2; usage >&2; exit 2 ;;
  esac
done

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
prefix="${PREFIX:-$HOME/.local}"
appdir="$prefix/share/voice-changer"
bindir="$prefix/bin"
icondir="$prefix/share/icons/hicolor/scalable/apps"
appdesk="$prefix/share/applications"

license_file="$here/LICENSE"
if [ ! -f "$license_file" ]; then
  echo "error: LICENSE is missing from the bundle (expected next to install.sh)." >&2
  exit 1
fi

version_file="$here/VERSION"
if [ ! -f "$version_file" ]; then
  echo "error: VERSION is missing from the bundle (expected next to install.sh)." >&2
  exit 1
fi
new_version="$(tr -d '[:space:]' < "$version_file")"
if [ -z "$new_version" ]; then
  echo "error: VERSION in the bundle is empty." >&2
  exit 1
fi

# Compare dotted versions (GNU sort -V); echoes -1, 0 or 1.
compare_versions() {
  local a="$1" b="$2" highest
  if [ "$a" = "$b" ]; then
    echo 0
    return
  fi
  highest="$(printf '%s\n%s\n' "$a" "$b" | sort -V | tail -n 1)"
  if [ "$highest" = "$a" ]; then echo 1; else echo -1; fi
}

# Stop before the license prompt if this exact version (or a newer one) is
# already installed in this prefix. Older installs are upgraded in place.
if [ -f "$appdir/VERSION" ]; then
  installed_version="$(tr -d '[:space:]' < "$appdir/VERSION")"
  case "$(compare_versions "$installed_version" "$new_version")" in
    0)
      echo "Voice Changer $new_version is already installed in $appdir."
      echo "Nothing to do."
      exit 0
      ;;
    1)
      echo "Voice Changer $installed_version is already installed in $appdir,"
      echo "which is newer than this bundle ($new_version)."
      echo "Nothing to do."
      exit 0
      ;;
  esac
  echo "Upgrading Voice Changer $installed_version → $new_version in $appdir."
elif [ -e "$appdir/app/voice-changer" ]; then
  echo "Found an older Voice Changer installation in $appdir (no version file);"
  echo "upgrading to $new_version."
fi

echo
echo "Voice Changer is free software, licensed under the GNU General Public"
echo "License, version 3 or (at your option) any later version."
echo
echo "It comes with ABSOLUTELY NO WARRANTY. To the extent permitted by law,"
echo "the copyright holders and authors accept NO LIABILITY for any loss or"
echo "damage arising from its use."
echo
echo "The full license text is in:"
echo "  $license_file"
echo

if [ "$assume_yes" -ne 1 ]; then
  # Prefer stdin; when the script is piped (curl | bash) fall back to the
  # controlling terminal. Only prompt if that really is a terminal.
  if [ -t 0 ]; then
    exec 3<&0
  elif { exec 3</dev/tty; } 2>/dev/null && [ -t 3 ]; then
    :
  else
    echo "error: no terminal available to confirm the license." >&2
    echo "       Re-run with --yes to accept the license non-interactively." >&2
    exit 1
  fi
  printf "Type 'yes' to accept the license and install: "
  reply=""
  read -r reply <&3 || true
  case "${reply,,}" in
    yes|y) ;;
    *)
      echo
      echo "License not accepted. Nothing was installed." >&2
      exit 1
      ;;
  esac
  echo
fi

for d in "$appdir" "$bindir" "$icondir" "$appdesk"; do
  mkdir -p "$d"
done

# Replace only our own files, leaving the rest of the folder alone.
rm -rf "$appdir/app" "$appdir/cli"
cp -a "$here/app" "$appdir/app"
cp -a "$here/cli" "$appdir/cli"
install -m 644 "$license_file" "$appdir/LICENSE"
install -m 644 "$version_file" "$appdir/VERSION"

ln -sfn "$appdir/app/voice-changer" "$bindir/voice-changer"
ln -sfn "$appdir/cli/vcvoice"       "$bindir/vcvoice"

install -m 644 "$here/voice-changer.svg" "$icondir/voice-changer.svg"
install -m 644 "$here/voice-changer.desktop" "$appdesk/voice-changer.desktop"

if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database "$appdesk" || true
fi
if command -v gtk-update-icon-cache >/dev/null 2>&1; then
  gtk-update-icon-cache -f -t "$prefix/share/icons/hicolor" >/dev/null 2>&1 || true
fi

echo "Installed to $appdir"
echo "  version:    $new_version"
echo "  menu entry: Voice Changer"
echo "  command:    $bindir/voice-changer"
echo "  cli:        $bindir/vcvoice"
echo "  license:    $appdir/LICENSE"
echo
if ! echo ":$PATH:" | grep -q ":$bindir:"; then
  echo "note: $bindir is not on PATH; add it to your shell profile to use 'voice-changer' / 'vcvoice'."
fi
