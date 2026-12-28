#!/usr/bin/env bash
# Builds and tests Histq for Linux in the shared Linux build VMs (VMPal Agent OS, ubuntu:22.04).
#
#   buildvm.sh <arm64|amd64> setup      packages, the Ubuntu 24.04 rootfs and Rust (idempotent); last line
#                                        "rootfs OK 24.04 <arch>"
#   buildvm.sh <arm64|amd64> sync       copy this checkout's Rust sources into /build/Histq/src
#   buildvm.sh <arm64|amd64> core-test  sync, then the root workspace's tests, on the image itself (no GTK), with
#                                        an old and a new git
#   buildvm.sh <arm64|amd64> gate       sync, then clippy, tests, release build and library check of linux/;
#                                        copies the programs to $OUT/out/<arch>; last line "gate OK <arch>"
#   buildvm.sh <arm64|amd64> clean      delete the build output (target/), keep the rootfs, Rust and crates
#
# HISTQ_SESSION names the session (required). The script takes the Linux lock (vmlock.sh acquire + switch) and
# never releases it: run vmlock.sh release when done, also after a failure. A command that fails in the VM fails
# the script with its exit code. Other codes: 2 usage, 75 lock held, 76 a Linux VM runs without a lock.
# Each run's output is kept in /Volumes/Thi2TB/vmpal-build/Histq/logs/<mode>-<arch>.log.
#
# The app needs GTK 4.14 and the image has 4.6, so linux/ is built against the rootfs as a sysroot. Mounts and
# unshare are refused in these VMs: the rootfs is only used through chroot (apt, tests, ldd) and paths. Root does
# apt, chroot and folders; builds and tests run as BUILD_USER. The rootfs stays owned by root, because root runs
# programs in it.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
TOP="$(git -C "$SCRIPT_DIR" rev-parse --show-toplevel)"
VMLOCK="$SCRIPT_DIR/vmlock.sh"
SSD=/Volumes/Thi2TB
REGISTRY="$SSD/vmpal-build/linux-vms.conf"
OUT="$SSD/vmpal-build/Histq"
VMPAL_MACHINE='/Applications/VMPal.app/Contents/Helpers/VMPalMachine.app/Contents/MacOS/VMPalMachine'

ROOT=/build/Histq
ROOTFS=$ROOT/rootfs
BUILD_USER=builder
BASE_VERSION=24.04.5
# The oldest git that Histq runs with: the image's own (2.34) has no `worktree list -z`.
GIT_VERSION=2.36.6
GIT_SHA256=3a54356dd0a6b23d7d0742952d5c86958ad8f797cbe41bd1952bc83ec429ea94
# A new one, for the tests of what the old one can't do: `git var` names its config files, a config names hooks.
NEW_GIT_VERSION=2.54.0
NEW_GIT_SHA256=f689162364c10de79ef89aa8dbf48731eb057e34edbbd20aca510ce0154681a3
# git, perl and ssh-keygen (openssh-client): the tests of core/. xz-utils and zlib1g-dev: the gits above.
IMAGE_PACKAGES=(build-essential ca-certificates clang curl git openssh-client perl pkg-config rsync xz-utils zlib1g-dev)
# libgcc-13-dev: clang links with the rootfs's own libgcc.
ROOTFS_PACKAGES=(libgtk-4-dev libadwaita-1-dev libwebkitgtk-6.0-dev libvte-2.91-gtk4-dev libgcc-13-dev)

usage() {
  echo "usage: HISTQ_SESSION=<session> buildvm.sh <arm64|amd64> <setup|sync|core-test|gate|clean>" >&2
  exit 2
}

fail() {
  echo "$*" >&2
  exit 1
}

vmpal() {
  if type -P vmpal >/dev/null 2>&1; then
    command vmpal "$@"
  else
    "$VMPAL_MACHINE" --cli "$@"
  fi
}

# --- run in the VM (sent there by vm_script) ------------------------------------------------------

# remove_dir <path>: rm -rf, only for a path below $ROOT that has no symlink or ".." in it.
remove_dir() {
  [[ $1 == "$ROOT"/?* && "$(realpath -m -- "$1")" == "$1" ]] || fail "refusing to remove $1"
  rm -rf -- "$1"
}

# ensure_packages <label> <root> <package>...: installs what is missing in <root> (/ or $ROOTFS).
ensure_packages() {
  local label="$1" root="$2" p missing=()
  shift 2
  for p in "$@"; do
    [[ "$(dpkg-query --admindir="$root/var/lib/dpkg" -W -f='${db:Status-Status}' "$p" 2>/dev/null)" == installed ]] ||
      missing+=("$p")
  done
  if [[ ${#missing[@]} -eq 0 ]]; then
    echo "$label packages: already installed"
    return
  fi
  echo "$label packages: installing ${missing[*]}"
  chroot "$root" apt-get update -q
  DEBIAN_FRONTEND=noninteractive chroot "$root" apt-get install -y -q --no-install-recommends "${missing[@]}"
}

setup_root() {
  local base="$ROOT/incoming/ubuntu-base-$BASE_VERSION-base-$ARCH.tar.gz" node
  ensure_packages image / "${IMAGE_PACKAGES[@]}"
  install -d -o root -g root "$ROOT"
  install -d -o "$BUILD_USER" -g "$BUILD_USER" "$ROOT"/{src,target,home,cache,cargo,rustup,git,git-new}
  install -d -o root -g root "$ROOT/incoming"
  # Left by the trial of 2026-12-27.
  remove_dir "$ROOT/probe"
  remove_dir "$ROOT/target/probe"

  if [[ -d $ROOTFS ]]; then
    echo "rootfs: already there"
  else
    echo "rootfs: unpacking Ubuntu base $BASE_VERSION"
    [[ -f $base ]] || curl --proto '=https' -fsSL -o "$base" \
      "https://cdimage.ubuntu.com/ubuntu-base/releases/24.04/release/${base##*/}"
    echo "$BASE_SHA256  $base" | sha256sum --check --quiet || { rm -f -- "$base"; fail "wrong sha256: ${base##*/}"; }
    remove_dir "$ROOTFS.new"
    mkdir "$ROOTFS.new"
    tar -xpzf "$base" --numeric-owner -C "$ROOTFS.new"
    mv "$ROOTFS.new" "$ROOTFS"
  fi
  for node in null:3 zero:5 random:8 urandom:9; do
    [[ -c $ROOTFS/dev/${node%:*} ]] || mknod -m 666 "$ROOTFS/dev/${node%:*}" c 1 "${node#*:}"
  done
  # No package may start a service from the chroot.
  printf '#!/bin/sh\nexit 101\n' >"$ROOTFS/usr/sbin/policy-rc.d"
  chmod 755 "$ROOTFS/usr/sbin/policy-rc.d"
  cp --remove-destination /etc/resolv.conf "$ROOTFS/etc/resolv.conf"
  ensure_packages rootfs "$ROOTFS" "${ROOTFS_PACKAGES[@]}"
}

setup_rust() {
  local bin="$ROOT/rustup/toolchains/$RUST_CHANNEL-$RUST_TARGET/bin"
  build_env
  if [[ -x $bin/cargo && -x $bin/cargo-clippy ]]; then
    echo "rust: already installed"
  else
    echo "rust: installing $RUST_CHANNEL"
    curl --proto '=https' -fsSL -o "$ROOT/cache/rustup-init.sh" https://sh.rustup.rs
    env -u RUSTUP_TOOLCHAIN sh "$ROOT/cache/rustup-init.sh" -y --no-modify-path --profile minimal \
      --component clippy --default-toolchain "$RUST_CHANNEL"
  fi
  cargo --version
  cargo clippy --version
}

setup_gits() {
  setup_git "$GIT_VERSION" "$GIT_SHA256" "$ROOT/git"
  setup_git "$NEW_GIT_VERSION" "$NEW_GIT_SHA256" "$ROOT/git-new"
}

# setup_git <version> <sha256> <prefix>: without https, which the tests don't use.
setup_git() {
  local version="$1" sha256="$2" prefix="$3"
  local tar="$ROOT/cache/git-$version.tar.xz" src="$ROOT/cache/git-$version"
  if [[ "$("$prefix/bin/git" --version 2>/dev/null)" == "git version $version" ]]; then
    echo "git $version: already installed"
    return
  fi
  echo "git $version: building"
  curl --proto '=https' -fsSL -o "$tar" "https://mirrors.edge.kernel.org/pub/software/scm/git/${tar##*/}"
  echo "$sha256  $tar" | sha256sum --check --quiet || { rm -f -- "$tar"; fail "wrong sha256: ${tar##*/}"; }
  remove_dir "$src"
  tar -xJf "$tar" -C "$ROOT/cache"
  make -s -C "$src" -j"$(nproc)" prefix="$prefix" \
    NO_CURL=1 NO_EXPAT=1 NO_GETTEXT=1 NO_OPENSSL=1 NO_PYTHON=1 NO_TCLTK=1 install >"$ROOT/cache/git-build.log" 2>&1 ||
    { tail -20 "$ROOT/cache/git-build.log"; fail "git $version: the build failed"; }
  remove_dir "$src"
  rm -f -- "$tar"
  "$prefix/bin/git" --version
}

check_rootfs() {
  local version arch audit
  # shellcheck disable=SC2016  # expanded in the rootfs
  version="$(chroot "$ROOTFS" sh -c '. /etc/os-release && echo "$VERSION_ID"')"
  arch="$(chroot "$ROOTFS" dpkg --print-architecture)"
  audit="$(chroot "$ROOTFS" dpkg --audit)"
  [[ -z $audit ]] || fail "rootfs: broken packages: $audit"
  [[ "$version $arch" == "${BASE_VERSION%.*} $ARCH" ]] || fail "rootfs: is $version $arch"
  echo "rootfs OK $version $arch"
}

# Changed files get the VM's current time, not the Mac's: cargo compares times, and a file of another worktree
# may differ and still be older than the last build. Unchanged files are left alone.
sync_src() {
  local tree="$ROOT/cache/sync"
  remove_dir "$tree"
  mkdir "$tree"
  tar -xf "$ROOT/incoming/src.tar" -C "$tree"
  rsync -rlp --checksum --delete "$tree/" "$ROOT/src/"
  remove_dir "$tree"
  echo "synced $(find "$ROOT/src" -type f | wc -l) files"
}

# RUSTUP_TOOLCHAIN overrides rust-toolchain.toml, whose Windows targets and rustfmt are not needed here.
build_env() {
  export HOME="$ROOT/home" XDG_CACHE_HOME="$ROOT/cache" CARGO_HOME="$ROOT/cargo" RUSTUP_HOME="$ROOT/rustup"
  export RUSTUP_TOOLCHAIN="$RUST_CHANNEL" PATH="$ROOT/cargo/bin:/usr/bin:/bin"
  CARGO_BUILD_JOBS="$(nproc)"
  export CARGO_BUILD_JOBS
}

# All tests with the oldest git, then those whose answers depend on its version with the new one, also when the first
# failed.
test_core() {
  local cargo_args=(--workspace --locked --no-fail-fast --target-dir "$ROOT/target/core") status=0
  build_env
  cd "$ROOT/src"
  HISTQ_TEST_GIT="$ROOT/git/bin/git" cargo test "${cargo_args[@]}" || status=$?
  echo "again with git $NEW_GIT_VERSION"
  HISTQ_TEST_GIT="$ROOT/git-new/bin/git" cargo test "${cargo_args[@]}" --test git_env_cache --test git_env || status=$?
  return "$status"
}

# The rootfs is the sysroot. The image can't start the result, so the test programs are only built here.
build_app() {
  local lib="$ROOTFS/usr/lib/$MACHINE-linux-gnu" var="CARGO_TARGET_${MACHINE^^}_UNKNOWN_LINUX_GNU"
  local cargo_args=(--workspace --locked --target "$RUST_TARGET" --target-dir "$ROOT/target/app")
  build_env
  export PKG_CONFIG_SYSROOT_DIR="$ROOTFS" PKG_CONFIG_ALLOW_CROSS=1
  export PKG_CONFIG_LIBDIR="$lib/pkgconfig:$ROOTFS/usr/share/pkgconfig"
  export "${var}_LINKER=clang" "${var}_RUSTFLAGS=-C link-arg=--sysroot=$ROOTFS"
  cd "$ROOT/src/linux"
  cargo clippy "${cargo_args[@]}" --all-targets -- -D warnings
  cargo test "${cargo_args[@]}" --no-run --message-format=json-render-diagnostics >"$ROOT/target/app/tests.json"
  # Cargo leaves a program there that the app no longer has.
  [[ ! -d $ROOT/target/app/$RUST_TARGET/release ]] || release_programs | xargs -r -d '\n' rm -f --
  cargo build "${cargo_args[@]}" --release
}

# in_rootfs <program> [<command>]: copies the program into the rootfs, runs it (or the command on it) there as
# BUILD_USER, and removes the copy. Root does only the chroot: BUILD_USER can change every path of the copy.
in_rootfs() (
  builder=(setpriv --reuid="$(id -u "$BUILD_USER")" --regid="$(id -g "$BUILD_USER")" --clear-groups)
  copy="$("${builder[@]}" mktemp "$ROOTFS/tmp/histq-run.XXXXXX")"
  trap '"${builder[@]}" rm -f -- "$copy"' EXIT
  "${builder[@]}" install -m 755 -- "$1" "$copy"
  shift
  chroot "$ROOTFS" "${builder[@]}" env HOME=/tmp "$@" "${copy#"$ROOTFS"}"
)

test_app() {
  local programs program
  # Only test programs: cargo also lists the app itself when there are integration tests.
  mapfile -t programs < <(grep -E '"profile":\{[^}]*"test":true' "$ROOT/target/app/tests.json" |
    sed -n 's/.*"executable":"\([^"]*\)".*/\1/p')
  [[ ${#programs[@]} -gt 0 ]] || fail "gate: cargo built no test program"
  for program in "${programs[@]}"; do
    echo "running ${program##*/}"
    in_rootfs "$program"
  done
}

release_programs() {
  find "$ROOT/target/app/$RUST_TARGET/release" -maxdepth 1 -type f -perm -u+x
}

# Every library that the release programs load must exist in the rootfs and belong to an Ubuntu package.
check_libraries() {
  local programs program out paths path real
  mapfile -t programs < <(release_programs)
  [[ ${#programs[@]} -gt 0 ]] || fail "ldd: the release build has no program"
  for program in "${programs[@]}"; do
    out="$(in_rootfs "$program" ldd 2>&1)" || fail "ldd: ${program##*/}: $out"
    [[ $out != *"not found"* ]] || fail "ldd: ${program##*/}: $(grep 'not found' <<<"$out")"
    mapfile -t paths < <(awk '$2 == "=>" { print $3; next } $1 ~ /^\// { print $1 }' <<<"$out")
    [[ ${#paths[@]} -gt 0 ]] || fail "ldd: ${program##*/}: no libraries in: $out"
    for path in "${paths[@]}"; do
      real="$(chroot "$ROOTFS" readlink -f -- "$path")"
      # Some packages still list /lib/... for a file that is in /usr/lib.
      chroot "$ROOTFS" dpkg -S "$real" >/dev/null 2>&1 || chroot "$ROOTFS" dpkg -S "${real#/usr}" >/dev/null 2>&1 ||
        fail "ldd: ${program##*/}: $real belongs to no package"
    done
    echo "ldd OK ${program##*/}: ${#paths[@]} libraries, all from packages"
  done
}

clean_target() {
  local dir
  echo "before: $(du -sh "$ROOT/target")"
  for dir in "$ROOT"/target/{app,core}; do remove_dir "$dir"; done
  echo "after: $(du -sh "$ROOT/target")"
}

# --- run on the Mac -------------------------------------------------------------------------------

# vm_script <function>: a bash script that runs one of the functions above.
vm_script() {
  echo 'set -euo pipefail'
  declare -p ARCH MACHINE RUST_TARGET RUST_CHANNEL ROOT ROOTFS BUILD_USER BASE_VERSION BASE_SHA256 \
    GIT_VERSION GIT_SHA256 NEW_GIT_VERSION NEW_GIT_SHA256 IMAGE_PACKAGES ROOTFS_PACKAGES
  declare -f fail remove_dir ensure_packages setup_root setup_rust setup_gits setup_git check_rootfs sync_src \
    build_env test_core build_app in_rootfs test_app release_programs check_libraries clean_target
  echo "$1"
}

vm_root() {
  vmpal exec "$VM" --cwd / -- /bin/bash -lc "$(vm_script "$1")"
}

vm_build() {
  vmpal exec "$VM" --cwd "$ROOT" -- /usr/bin/setpriv --reuid="$BUILD_USER" --regid="$BUILD_USER" --init-groups \
    /bin/bash -c "$(vm_script "$1")"
}

do_setup() {
  vm_root setup_root
  vm_build setup_rust
  vm_build setup_gits
  vm_root check_rootfs
}

# The tracked and unignored files of the Rust workspaces that exist, without dotenv files. The tests of core/ read the
# fixtures of both apps.
do_sync() {
  local tar="$OUT/incoming/src-$ARCH.tar" list path
  list="$(mktemp)"
  git -C "$TOP" ls-files -z --cached --others --exclude-standard -- core linux Cargo.toml Cargo.lock \
    rust-toolchain.toml scripts/make-fixtures.sh windows/tests/Histq.Core.Tests/Fixtures \
    ':(exclude,glob)**/*.env' ':(exclude,glob)**/.env.*' |
    while IFS= read -r -d '' path; do
      [[ ! -e $TOP/$path && ! -L $TOP/$path ]] || printf '%s\0' "$path"
    done >"$list"
  COPYFILE_DISABLE=1 tar -cf "$tar" --no-xattrs --no-mac-metadata -C "$TOP" --null -T "$list"
  rm -f -- "$list"
  vmpal cp "$tar" "$VM:$ROOT/incoming/src.tar" >/dev/null
  vm_build sync_src
}

do_clean() {
  vm_build clean_target
}

do_core_test() {
  do_sync
  vm_build test_core
}

do_gate() {
  local out="$OUT/out/$ARCH" programs program
  # First, so that a failed gate leaves no older program to deploy.
  rm -rf -- "$out"
  do_sync
  vm_build build_app
  vm_root test_app
  vm_root check_libraries
  programs="$(vm_build release_programs)"
  mkdir -p "$out"
  while IFS= read -r program; do
    vmpal cp "$VM:$program" "$out/${program##*/}" >/dev/null
  done <<<"$programs"
  echo "gate OK $ARCH"
}

[[ $# -eq 2 ]] || usage
ARCH="$1" MODE="$2"
case "$ARCH" in
  arm64)
    MACHINE=aarch64
    BASE_SHA256=a91d5a93010193712d346d761372b7c9db6dfcf093893161c64ca107f05914f2
    ;;
  amd64)
    MACHINE=x86_64
    BASE_SHA256=e77b6f10c2590cef872b33ee9f635a0e3fd1f57fb074c0e52b5c7f56147a0c86
    ;;
  *) usage ;;
esac
case "$MODE" in
  setup | sync | core-test | gate | clean) ;;
  *) usage ;;
esac
[[ -n ${HISTQ_SESSION:-} ]] || { echo "HISTQ_SESSION is required" >&2; exit 2; }

RUST_TARGET=$MACHINE-unknown-linux-gnu
RUST_CHANNEL="$(sed -n 's/^channel = "\(.*\)"$/\1/p' "$TOP/rust-toolchain.toml")"
[[ -n $RUST_CHANNEL ]] || fail "no channel in rust-toolchain.toml"
[[ -d $SSD ]] || fail "not ready: $SSD is not mounted"
VM="$(sed -n "s/^build-$ARCH=//p" "$REGISTRY")"
[[ -n $VM ]] || fail "not ready: no build-$ARCH in $REGISTRY"

"$VMLOCK" acquire "buildvm $ARCH $MODE"
"$VMLOCK" switch "$VM"
STATUS="$(vmpal status "$VM" --json)"
jq -e '.controller == "free" and (.mask.state // "off") == "off" and .executionAvailable' <<<"$STATUS" >/dev/null ||
  fail "not ready: the build-$ARCH VM is in use or can't run commands"

mkdir -p "$OUT/incoming" "$OUT/logs"
"do_${MODE//-/_}" 2>&1 | tee "$OUT/logs/$MODE-$ARCH.log"
