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
#   windows/scripts/vm-build.sh -Pack -Version 0.8.5 -Arch both   # Velopack release pack (see vm-build.ps1)
#
# Arguments go as they are to vm-build.ps1 (see its help). Builds the Rust core's DLLs here first (scripts/build-core.sh
# --windows), then mirrors the tracked and untracked, not ignored sources (windows/ and scripts/make-fixtures.sh, which
# the tests run), the undo journals and the hosting JSON of the core's tests, and core/out/windows-<arch> (the DLL and its
# build-info.txt; no Rust sources) to
# ~/Downloads/HistqBuild-src, the VM's Z:\Downloads\HistqBuild-src, keeping timestamps so MSBuild stays incremental,
# then runs vm-build.ps1 there.
# Install a build for QA with vm-install.ps1 -Folder C:\Build\Histq\out\<arch>.
# It also passes the Mac commit sha (-Commit) and, when `git status --porcelain` is empty for windows,
# scripts/make-fixtures.sh and the core's sources (untracked files count as dirty, the mirror copies them), -Clean: the
# mirror has no .git. A -Pack refuses a dirty tree, or a core DLL built from one, except for a -dev version. The
# Bitbucket client secret reaches the VM by variable name only (HISTQ_BITBUCKET_CLIENT_SECRET, from the environment or
# Config/Secrets.xcconfig), never in an argument or output.
set -euo pipefail

VM="${WINVM:?set WINVM to the VMPal name or id of the Windows build VM}"
if command -v vmpal >/dev/null; then
  VMPAL=(vmpal)
else
  VMPAL=('/Applications/VMPal.app/Contents/Helpers/VMPalMachine.app/Contents/MacOS/VMPalMachine' --cli)
fi

repo=$(git -C "$(dirname "$0")" rev-parse --show-toplevel)
mirror="$HOME/Downloads/HistqBuild-src"
"$repo/scripts/build-core.sh" --windows
mkdir -p "$mirror"
# The first match wins: core/out is gitignored, so its rules come before the .gitignore filter.
rsync -a --delete --delete-excluded --exclude='.DS_Store' \
  --include='/core/' --include='/core/out/' \
  --include='/core/out/windows-arm64/***' --include='/core/out/windows-x64/***' \
  --include='/core/histq-core/' --include='/core/histq-core/tests/' --include='/core/histq-core/tests/fixtures/' \
  --include='/core/histq-core/tests/fixtures/undo/***' \
  --include='/core/histq-core/tests/fixtures/hosting/***' \
  --filter='dir-merge,- .gitignore' \
  --include='/windows/***' --include='/scripts/' --include='/scripts/make-fixtures.sh' --exclude='*' \
  "$repo/" "$mirror/"

sha=$(git -C "$repo" rev-parse HEAD)
extra=(-Commit "$sha")
if [[ -z "$(git -C "$repo" status --porcelain -- windows scripts/make-fixtures.sh \
  core Cargo.toml Cargo.lock rust-toolchain.toml)" ]]; then
  extra+=(-Clean)
fi

env_args=()
args_lc=$(printf ' %s ' "$*" | tr '[:upper:]' '[:lower:]')
if [[ "$args_lc" =~ [[:space:]]-pack([[:space:]:]) ]]; then
  # The version goes into paths and MSBuild properties: X.Y.Z or 0.0.<n>-dev only (checked again by vm-build.ps1).
  version=""
  prev=""
  for a in "$@"; do
    [[ "$prev" == [-/][Vv]ersion && -z "$version" ]] && version="$a"
    case "$a" in
      [-/][Vv]ersion:*) version="${a#*:}" ;;
    esac
    prev="$a"
  done
  if [[ ! "$version" =~ ^([0-9]+\.[0-9]+\.[0-9]+|0\.0\.[0-9]+-dev)$ ]]; then
    echo "error: -Pack needs -Version X.Y.Z or 0.0.<n>-dev, got '$version'" >&2
    exit 2
  fi
  if [[ "$version" != *-dev ]]; then
    "$repo/scripts/build-core.sh" --check --windows
    for a in arm64 x64; do
      grep -qx 'clean=true' "$repo/core/out/windows-$a/build-info.txt" || {
        echo "error: the Rust core for $a was built from uncommitted changes (core/, Cargo.toml, Cargo.lock or rust-toolchain.toml): commit them first" >&2
        exit 1
      }
    done
  fi
  if [[ -z "${HISTQ_BITBUCKET_CLIENT_SECRET:-}" && -f "$repo/Config/Secrets.xcconfig" ]]; then
    # Strip CR, a trailing // comment, surrounding whitespace and quotes (the value is never printed).
    HISTQ_BITBUCKET_CLIENT_SECRET=$(sed -n 's/^[[:space:]]*HISTQ_BITBUCKET_CLIENT_SECRET[[:space:]]*=//p' "$repo/Config/Secrets.xcconfig" | head -1 |
      tr -d '\r' | sed -e 's:[[:space:]]//.*$::' -e 's/^[[:space:]]*//' -e 's/[[:space:]]*$//' -e 's/^"\(.*\)"$/\1/' -e "s/^'\(.*\)'\$/\1/")
  fi
  if [[ -n "${HISTQ_BITBUCKET_CLIENT_SECRET:-}" ]]; then
    export HISTQ_BITBUCKET_CLIENT_SECRET
    env_args=(--env HISTQ_BITBUCKET_CLIENT_SECRET)
  else
    echo "warning: no HISTQ_BITBUCKET_CLIENT_SECRET: this release has no Bitbucket sign-in." >&2
  fi
fi

exec "${VMPAL[@]}" exec "$VM" ${env_args[@]+"${env_args[@]}"} --timeout 2h -- powershell.exe -NoProfile -ExecutionPolicy Bypass \
  -File 'Z:\Downloads\HistqBuild-src\windows\scripts\vm-build.ps1' "${extra[@]}" "$@"
