#!/usr/bin/env bash
#
# Build a self-contained Linux bundle from source.
#
#   ./packaging/publish.sh              # linux-x64 (default)
#   ./packaging/publish.sh linux-arm64  # 64-bit ARM (Raspberry Pi 4/5, etc.)
#
# The result lands in publish/<rid>/ with the desktop app in app/, the command
# line tool in cli/, and the installer + desktop entry next to them. Nothing is
# installed; run install.sh from that folder (or copy it to the target machine)
# to put the app in ~/.local.
#
set -euo pipefail

rid="${1:-linux-x64}"
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
out="$root/publish/$rid"
version="$(tr -d '[:space:]' < "$root/VERSION")"

if ! command -v dotnet >/dev/null 2>&1; then
  echo "error: the .NET SDK (10.0 or newer) is not on PATH." >&2
  echo "       Install it from https://dotnet.microsoft.com/download" >&2
  exit 1
fi

echo "Publishing Voice Changer $version for $rid"
rm -rf "$out"
# Start from scratch: a stale obj/ would keep the old DebugType and with it the
# absolute PDB path inside the assemblies.
rm -rf "$root"/src/*/obj "$root"/src/*/bin

dotnet publish "$root/src/VoiceChanger.App/VoiceChanger.App.csproj" \
  -c Release -r "$rid" --self-contained true \
  -p:DebugType=none -o "$out/app"

dotnet publish "$root/src/VoiceChanger.Cli/VoiceChanger.Cli.csproj" \
  -c Release -r "$rid" --self-contained true \
  -p:DebugType=none -o "$out/cli"

cp "$root/packaging/voice-changer.desktop" "$out/"
cp "$root/packaging/voice-changer.svg"     "$out/"
cp "$root/packaging/install.sh"            "$out/"
cp "$root/LICENSE"                         "$out/"
printf '%s\n' "$version" > "$out/VERSION"
chmod +x "$out/install.sh" "$out/app/voice-changer" "$out/cli/vcvoice"

echo
echo "Built:  $out"
echo "  app:  $out/app/voice-changer"
echo "  cli:  $out/cli/vcvoice"
echo
echo "Install for the current user:"
echo "  $out/install.sh"
