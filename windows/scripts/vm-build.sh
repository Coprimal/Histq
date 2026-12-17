#!/usr/bin/env bash
# Builds the Windows port in the Windows VM (VMPal) from this checkout, instead of waiting for CI (the WinUI build needs
# Windows: its XAML compiler, makepri.exe and mt.exe are Windows-only exes).
#
# WINVM must be set to the Windows VM's VMPal name or id (e.g. WINVM=<id> windows/scripts/vm-build.sh -Test):
#
#   windows/scripts/vm-build.sh                      # Debug app, arm64 -> C:\Build\Histq\out\arm64\app
#   windows/scripts/vm-build.sh -Arch both -Test     # both apps (x64 cross-published), then the tests
#   windows/scripts/vm-build.sh -Configuration Release -Arch x64
#   windows/scripts/vm-build.sh -NoApp -Test         # tests only
#
# Arguments go as they are to vm-build.ps1 (see its help). Mirrors the tracked and untracked, not ignored
# sources (windows/ and scripts/make-fixtures.sh, which the tests run) to ~/Downloads/HistqBuild-src, the VM's
# Z:\Downloads\HistqBuild-src, keeping timestamps so MSBuild stays incremental, then runs vm-build.ps1 there.
# Install a build for QA with vm-install.ps1 -Folder C:\Build\Histq\out\<arch>.
set -euo pipefail

VM="${WINVM:?set WINVM to the VMPal name or id of the Windows build VM}"
if command -v vmpal >/dev/null; then
  VMPAL=(vmpal)
else
  VMPAL=('/Applications/VMPal.app/Contents/Helpers/VMPalMachine.app/Contents/MacOS/VMPalMachine' --cli)
fi

repo=$(git -C "$(dirname "$0")" rev-parse --show-toplevel)
mirror="$HOME/Downloads/HistqBuild-src"
mkdir -p "$mirror"
rsync -a --delete --delete-excluded \
  --filter='dir-merge,- .gitignore' --exclude='.DS_Store' \
  --include='/windows/***' --include='/scripts/' --include='/scripts/make-fixtures.sh' --exclude='*' \
  "$repo/" "$mirror/"

exec "${VMPAL[@]}" exec "$VM" --timeout 2h -- powershell.exe -NoProfile -ExecutionPolicy Bypass \
  -File 'Z:\Downloads\HistqBuild-src\windows\scripts\vm-build.ps1' "$@"
