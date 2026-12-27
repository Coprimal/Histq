#!/usr/bin/env bash
# Builds the Rust core (core/, release profile) for the apps that link it, into the gitignored core/out/<target>/:
#   host                       libhistq_ffi.dylib, for the C# tests on this Mac
#   apple                      libhistq_ffi.a (arm64), histq_core.h, module.modulemap, for Swift
#   windows-arm64, windows-x64 histq_ffi.dll
# --apple also writes what the Swift package links, Packages/HistqCore/Binaries/HistqCoreFFI.xcframework (gitignored).
# Each folder also gets a build-info.txt: hash= (of core/, Cargo.toml, Cargo.lock and rust-toolchain.toml), clean= (true
# when git has no uncommitted change in them) and rustc=. hc_build_info() in the library reports the same three values.
#
# Usage: scripts/build-core.sh --host | --apple | --windows | --all [--no-ssd]
#        scripts/build-core.sh --lint-windows [--no-ssd]            clippy for both Windows targets, no warning allowed
#        scripts/build-core.sh --check --host | --apple | --windows builds nothing; exit 1 when that output is missing
#                                                                   or was built from another source
#
# Cargo builds on the SSD that .cargo/config.toml names (CONTRIBUTING.md, "Cargo build cache"). --no-ssd builds in
# target/ instead, on a CI runner only. On a Mac the Windows targets need cargo-xwin and Homebrew's llvm.
set -euo pipefail

die() { echo "build-core.sh: $*" >&2; exit 1; }
note() { echo "build-core.sh: $*" >&2; }
usage() {
  echo "usage: build-core.sh --host|--apple|--windows|--all|--lint-windows [--no-ssd]" >&2
  echo "       build-core.sh --check --host|--apple|--windows" >&2
  exit 2
}

MODE="" CHECK=0 SSD=1
for arg in "$@"; do
  case "$arg" in
    --host | --apple | --windows | --all | --lint-windows) [ -z "$MODE" ] || usage; MODE="${arg#--}" ;;
    --check) CHECK=1 ;;
    --no-ssd) SSD=0 ;;
    *) usage ;;
  esac
done
case "$CHECK:$MODE" in *: | 1:all | 1:lint-windows) usage ;; esac
[ $SSD -eq 1 ] || [ -n "${CI:-}" ] || die "--no-ssd is only for a CI runner (CI is not set)"

# Cargo and rustup read .cargo/config.toml and rust-toolchain.toml from the current folder.
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)"
cd "$ROOT"
SOURCES=(core Cargo.toml Cargo.lock rust-toolchain.toml)
INFO=build-info.txt
# SwiftPM takes a local binary target only from inside its package.
PACKAGE_OUT=Packages/HistqCore/Binaries

# --- ignored files ---------------------------------------------------------------------------------------------------

# Cargo compiles a file that git ignores (`build/` and `release/` match in every folder), but the source hash and
# `git status` do not see it.
ignored="$(git -c core.quotePath=true ls-files --others --ignored --exclude-standard -- \
  core ':(exclude)core/out' ':(exclude,glob)core/**/.DS_Store')" || die "git ls-files failed"
[ -z "$ignored" ] ||
  die "git ignores these files in core/, so the source hash would miss them: rename, move or delete them"$'\n'"$ignored"

# --- source hash -----------------------------------------------------------------------------------------------------

# Only git computes it, with fixed settings, so it is the same on macOS and in Git Bash: autocrlf=input reads every text
# file with LF, whatever the checkout wrote. hash-object understands the quotes ls-files puts around an unusual path.
# Every step returns its failure: `set -e` is off inside $(…).
source_hash() {
  local files deleted ids
  files="$(git -c core.quotePath=true ls-files --cached --others --exclude-standard -- "${SOURCES[@]}" |
    LC_ALL=C sort -u)" || return 1
  deleted="$(git -c core.quotePath=true ls-files --deleted -- "${SOURCES[@]}" | LC_ALL=C sort -u)" || return 1
  files="$(LC_ALL=C comm -23 <(printf '%s\n' "$files") <(printf '%s\n' "$deleted"))" || return 1
  ids="$(printf '%s\n' "$files" |
    git -c core.autocrlf=input -c core.safecrlf=false hash-object --stdin-paths)" || return 1
  printf '%s\n%s\n' "$files" "$ids" | git hash-object --stdin
}

# --- check -----------------------------------------------------------------------------------------------------------

# check_output <folder> <library>
check_output() {
  local out="$1" built
  [ -f "$out/$2" ] && [ -f "$out/$INFO" ] || die "$out is missing: run scripts/build-core.sh --$MODE"
  built="$(sed -n 's/^hash=//p' "$out/$INFO")"
  [ "$built" = "$HASH" ] ||
    die "$out is out of date (built from $built, the source is $HASH): run scripts/build-core.sh --$MODE"
  LC_ALL=C grep -aqF "$HASH" "$out/$2" || die "$out/$2 does not contain its hash: delete $out and build again"
}

if [ $CHECK -eq 1 ]; then
  HASH="$(source_hash)" || die "cannot hash ${SOURCES[*]}"
  case "$MODE" in
    host) check_output core/out/host libhistq_ffi.dylib ;;
    apple) check_output "$PACKAGE_OUT" HistqCoreFFI.xcframework/macos-arm64/libhistq_ffi.a ;;
    windows)
      check_output core/out/windows-arm64 histq_ffi.dll
      check_output core/out/windows-x64 histq_ffi.dll
      ;;
  esac
  exit 0
fi

# --- build environment -----------------------------------------------------------------------------------------------

unset CARGO_TARGET_DIR CARGO_BUILD_TARGET_DIR
if [ $SSD -eq 1 ]; then
  config=.cargo/config.toml
  [ -f "$config" ] || die "$config is missing: copy $config.example (see CONTRIBUTING.md)"
  TARGET_DIR="$(sed -nE "s/^[[:space:]]*target-dir[[:space:]]*=[[:space:]]*[\"']([^\"']+)[\"'].*/\1/p" "$config")"
  case "$TARGET_DIR" in /Volumes/?*/?*) ;; *) die "target-dir in $config is not on a /Volumes/<name>" ;; esac
  volume="${TARGET_DIR#/Volumes/}"
  volume="/Volumes/${volume%%/*}"
  # A folder left behind by an unplugged disk is on the same device as /Volumes itself.
  [ -d "$volume" ] && [ "$(/usr/bin/stat -f %d "$volume")" != "$(/usr/bin/stat -f %d /Volumes)" ] ||
    die "the SSD volume $volume of $config is not mounted"
  export XWIN_CACHE_DIR="${TARGET_DIR%/*}/xwin-cache"
else
  TARGET_DIR="$ROOT/target"
fi
export CARGO_TARGET_DIR="$TARGET_DIR" XWIN_ACCEPT_LICENSE=1

# Xcode's PATH has neither rustup's cargo nor Homebrew. llvm goes last, so Apple's clang stays the default one.
CARGO_DIR="${CARGO_HOME:-$HOME/.cargo}"
export PATH="$CARGO_DIR/bin:$PATH:/opt/homebrew/opt/llvm/bin"
command -v cargo >/dev/null || die "cargo not found: install rustup"

ON_MAC=0
[ "$(uname -s)" != Darwin ] || ON_MAC=1

# cargo_for <triple> <cargo arguments…>: a Mac links Windows targets through cargo-xwin, a Windows runner has MSVC.
cargo_for() {
  local triple="$1"
  shift
  case "$ON_MAC:$triple" in
    1:*-windows-msvc) cargo xwin "$@" ;;
    *) cargo "$@" ;;
  esac
}

# rustc on Windows sees C:\…, not Git Bash's /c/….
native() { if command -v cygpath >/dev/null; then cygpath -w "$1"; else printf '%s\n' "$1"; fi; }

# --- build -----------------------------------------------------------------------------------------------------------

# check_dll <dll> <machine>: its machine type, the functions of the header, and no C runtime the user must install.
check_dll() {
  local dump name crt
  if ! command -v llvm-readobj >/dev/null; then
    [ $ON_MAC -eq 0 ] || die "llvm-readobj not found: brew install llvm"
    note "SKIPPED the machine, export and import checks of $1: no llvm-readobj"
    return
  fi
  dump="$(llvm-readobj --file-headers --coff-exports --coff-imports "$1" | tr -d '\r')" || die "cannot read $1"
  grep -q "^ *Machine: .*($2)" <<<"$dump" || die "$1 is not for machine $2"
  [ -n "$FUNCTIONS" ] || die "found no function in histq_core.h"
  for name in $FUNCTIONS; do
    grep -q "^ *Name: $name\$" <<<"$dump" || die "$1 does not export $name"
  done
  crt="$(grep -iE '^ *Name: (vcruntime|msvcp|ucrtbase|api-ms-win-crt-)' <<<"$dump" || true)"
  [ -z "$crt" ] || die "$1 imports a C runtime: $crt"
  note "$1: machine $2, $(wc -w <<<"$FUNCTIONS" | tr -d ' ') hc_ exports, no C runtime import"
}

# publish <folder>: puts $STAGE there as a whole. An unchanged folder stays, so Xcode does not link again. The old one is
# renamed before it is deleted: an interrupted run leaves no half of it.
publish() {
  if diff -rq "$STAGE" "$1" >/dev/null 2>&1; then
    rm -rf "$STAGE"
  else
    [ ! -e "$1" ] || mv "$1" "$STAGE.old"
    mv "$STAGE" "$1"
    rm -rf "$STAGE.old"
  fi
}

# build <triple> <folder in core/out> <library> [more files for the folder…]
build() {
  local triple="$1" out="core/out/$2" library="$3" flags hash changes
  STAGE="core/out/.$2.$$"
  shift 3
  # Panic messages carry source paths: keep this machine's folders out of them. No leading slash, or Git Bash would
  # rewrite it. \x1f separates the flags, so a path may have spaces.
  flags="--remap-path-prefix=$(native "$ROOT")=histq"$'\x1f'"--remap-path-prefix=$(native "$CARGO_DIR")=cargo"
  case "$triple" in
    *-apple-darwin) flags="$flags"$'\x1f'"-Clink-arg=-Wl,-install_name,@rpath/libhistq_ffi.dylib" ;;
    *-windows-msvc) flags="$flags"$'\x1f'"-Ctarget-feature=+crt-static" ;;
  esac
  # The C runtime's debug files are not in the xwin cache: one warning per object file.
  case "$ON_MAC:$triple" in 1:*-windows-msvc) flags="$flags"$'\x1f'"-Clink-arg=/IGNORE:4099" ;; esac

  hash="$(source_hash)" || die "cannot hash ${SOURCES[*]}"
  changes="$(git --no-optional-locks status --porcelain --untracked-files=all -- "${SOURCES[@]}")" ||
    die "git status failed"
  HISTQ_CORE_CLEAN=true
  [ -z "$changes" ] || HISTQ_CORE_CLEAN=false
  export HISTQ_CORE_HASH="$hash" HISTQ_CORE_CLEAN HISTQ_CORE_RUSTC="$RUSTC_VERSION"

  note "building $out"
  # --locked: a build must not change Cargo.lock, which is part of the hash.
  CARGO_ENCODED_RUSTFLAGS="$flags" cargo_for "$triple" build --release --locked -p histq-ffi --target "$triple" ||
    die "the build of $out failed"

  mkdir -p "$STAGE"
  cp "$TARGET_DIR/$triple/release/$library" "$@" "$STAGE/"
  # Checked in the copy: other worktrees build into the same Cargo folder.
  LC_ALL=C grep -aqF "$hash" "$STAGE/$library" || die "$library does not contain its hash $hash"
  case "$triple" in
    aarch64-pc-windows-msvc) check_dll "$STAGE/$library" 0xAA64 ;;
    x86_64-pc-windows-msvc) check_dll "$STAGE/$library" 0x8664 ;;
  esac
  [ "$(source_hash)" = "$hash" ] || die "the source changed during the build: run it again"
  printf 'hash=%s\nclean=%s\nrustc=%s\n' "$hash" "$HISTQ_CORE_CLEAN" "$RUSTC_VERSION" >"$STAGE/$INFO"

  publish "$out"
  note "$out: $hash, clean=$HISTQ_CORE_CLEAN"
}

build_apple_library() { build aarch64-apple-darwin "$@"; }
build_host() { build_apple_library host libhistq_ffi.dylib; }
build_apple() {
  build_apple_library apple libhistq_ffi.a core/histq-ffi/include/histq_core.h core/histq-ffi/include/module.modulemap
  STAGE="core/out/.package.$$"
  # In a folder of their own: Xcode puts the headers of every xcframework into one include/, where another
  # module.modulemap would clash with this one.
  mkdir -p "$STAGE/include/HistqCoreFFI"
  cp core/out/apple/histq_core.h core/out/apple/module.modulemap "$STAGE/include/HistqCoreFFI/"
  xcodebuild -create-xcframework -library core/out/apple/libhistq_ffi.a -headers "$STAGE/include" \
    -output "$STAGE/HistqCoreFFI.xcframework" >/dev/null || die "cannot create the xcframework"
  rm -rf "$STAGE/include"
  cp "core/out/apple/$INFO" "$STAGE/"
  publish "$PACKAGE_OUT"
}
build_windows() {
  build aarch64-pc-windows-msvc windows-arm64 histq_ffi.dll
  build x86_64-pc-windows-msvc windows-x64 histq_ffi.dll
}

if [ "$MODE" = lint-windows ]; then
  for triple in aarch64-pc-windows-msvc x86_64-pc-windows-msvc; do
    cargo_for "$triple" clippy --locked --workspace --all-targets --target "$triple" -- -D warnings
  done
  exit 0
fi

RUSTC_VERSION="$(rustc --version)"
MACOSX_DEPLOYMENT_TARGET="$(sed -nE 's/^ *macOS: "([0-9.]+)".*/\1/p' project.yml)"
[ -n "$MACOSX_DEPLOYMENT_TARGET" ] || die "found no macOS deployment target in project.yml"
export MACOSX_DEPLOYMENT_TARGET
FUNCTIONS="$(sed -nE 's/^[a-z][a-z0-9_ ]*[ *](hc_[a-z_]+)\(.*/\1/p' core/histq-ffi/include/histq_core.h)"

STAGE=""
trap '[ -z "$STAGE" ] || rm -rf "$STAGE" "$STAGE.old"' EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

case "$MODE" in
  host) build_host ;;
  apple) build_apple ;;
  windows) build_windows ;;
  all)
    build_host
    build_apple
    build_windows
    ;;
esac
