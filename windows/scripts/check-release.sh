#!/usr/bin/env bash
# Checks a Windows pack folder (the output of vm-build.sh -Pack, after fetch-release.sh) (M13).
#
# Usage: windows/scripts/check-release.sh <dir> <version> [--dev] [--commit <sha>]
#   <dir> holds win-arm64/ and win-x64/ plus build-info.json. Per arch it needs Histq-win-<arch>-Setup.exe,
#   Histq-<v>-win-<arch>-full.nupkg, Histq-win-<arch>-Portable.zip and releases.win-<arch>.json; the feed must name
#   the nupkg and the version; the PE machine type of Histq.exe inside the nupkg must match the arch (Histq.dll: the arch or 0x14C, managed AnyCPU).
#   The Rust core, histq_ffi.dll beside Histq.exe, must have exactly the arch's PE machine type. Release mode: it must
#   also contain the core's source hash at --commit (as scripts/build-core.sh computes it, here from git, so the commit
#   must be in this repository, exit 2 when not). With --dev the hash is not checked: the tree may have been dirty.
#   build-info.json: version equals <version>; commit equals --commit (required in release mode, exit 2 without); clean is true (release mode only).
#   Release mode (default): the version must not end in -dev; no lib/ dll or exe of the nupkg holds QaFlags,
#   SpikeHarness, Histq.App.Debug (UTF-8 or UTF-16LE) or the UTF-16 string HISTQ_UPDATE_URL.
#   --dev: the UTF-16 string HISTQ_UPDATE_URL is required in some lib/ dll or exe (the update override build).
#   Exit 0 on pass, 1 on any failure (each line names the file or row), 2 on bad arguments.
set -euo pipefail

usage() { echo "usage: check-release.sh <dir> <version> [--dev] [--commit <sha>]" >&2; exit 2; }
[ $# -ge 2 ] || usage
DIR=$1; V=$2; shift 2
DEV=0; COMMIT=""
while [ $# -gt 0 ]; do
  case "$1" in
    --dev) DEV=1; shift ;;
    --commit) [ $# -ge 2 ] || usage; COMMIT=$2; shift 2 ;;
    *) usage ;;
  esac
done
[ -d "$DIR" ] || { echo "check-release: $DIR is not a directory" >&2; exit 2; }
[[ "$V" =~ ^[0-9][0-9A-Za-z._+-]*$ ]] && [[ "$V" != *..* ]] || usage
[ "$DEV" = 1 ] || [ -n "$COMMIT" ] || { echo "check-release: release mode requires --commit <sha>" >&2; usage; }

REPO=$(cd "$(dirname "$0")/../.." && pwd)

# core_hash <commit>: what source_hash in scripts/build-core.sh gives for a clean checkout of it. The blobs go through
# hash-object again because it reads text with LF, so the id of a file committed with CRLF is not its blob's.
core_hash() {
  local tree files ids entry path
  tree=$(git -C "$REPO" -c core.quotePath=true ls-tree -r --full-tree "$1" -- core Cargo.toml Cargo.lock rust-toolchain.toml |
    LC_ALL=C sort -t $'\t' -k 2) || return 1
  [ -n "$tree" ] || return 1
  files=$(cut -f 2 <<<"$tree")
  ids=$(while IFS=$'\t' read -r entry path; do
    git -C "$REPO" cat-file blob "${entry##* }" |
      git -C "$REPO" -c core.autocrlf=input -c core.safecrlf=false hash-object --stdin --path "$path" || exit 1
  done <<<"$tree") || return 1
  printf '%s\n%s\n' "$files" "$ids" | git hash-object --stdin
}

CORE_HASH=""
if [ "$DEV" = 0 ]; then
  git -C "$REPO" cat-file -e "$COMMIT^{commit}" 2>/dev/null ||
    { echo "check-release: commit $COMMIT is not in the repository $REPO" >&2; exit 2; }
  CORE_HASH=$(core_hash "$COMMIT") || { echo "check-release: cannot hash the Rust core at commit $COMMIT" >&2; exit 2; }
fi

exec python3 -I - "$DIR" "$V" "$DEV" "$COMMIT" "$CORE_HASH" <<'PY'
import sys, os, json, zipfile, struct

root, v, dev, commit, core_hash = sys.argv[1], sys.argv[2], sys.argv[3] == "1", sys.argv[4], sys.argv[5]
fails = []
def fail(row, msg):
    fails.append("FAIL %s: %s" % (row, msg))

if not dev and v.endswith("-dev"):
    fail("version", "%s is a -dev version (release mode)" % v)

# build-info.json
bi = os.path.join(root, "build-info.json")
try:
    with open(bi, encoding="utf-8-sig") as f:
        info = json.load(f)
    if info.get("version") != v:
        fail("build-info.json", "version %r, expected %r" % (info.get("version"), v))
    if commit and info.get("commit") != commit:
        fail("build-info.json", "commit %r, expected %r" % (info.get("commit"), commit))
    if not dev and info.get("clean") is not True:
        fail("build-info.json", "clean flag is not true")
except FileNotFoundError:
    fail("build-info.json", "missing")
except Exception as e:
    fail("build-info.json", "unreadable (%s)" % type(e).__name__)

# .NET metadata keeps namespace and type name as separate strings, so the type names are listed on their own.
FORBIDDEN = ["QaFlags", "SpikeHarness", "Histq.App.Debug"]
MAX_MEMBER = 512 * 1024 * 1024
MACHINE = {"arm64": 0xAA64, "x64": 0x8664}

def pe_machine(data):
    if len(data) < 0x40 or data[:2] != b"MZ":
        return None
    off = struct.unpack_from("<I", data, 0x3C)[0]
    if data[off:off + 4] != b"PE\0\0":
        return None
    return struct.unpack_from("<H", data, off + 4)[0]

for arch in ("arm64", "x64"):
    d = "win-" + arch
    nupkg = "Histq-%s-win-%s-full.nupkg" % (v, arch)
    feed = "releases.win-%s.json" % arch
    files = ["Histq-win-%s-Setup.exe" % arch, nupkg, "Histq-win-%s-Portable.zip" % arch, feed]
    missing = False
    for fn in files:
        if not os.path.isfile(os.path.join(root, d, fn)):
            fail("%s/%s" % (d, fn), "missing"); missing = True

    # feed
    fp = os.path.join(root, d, feed)
    if os.path.isfile(fp):
        try:
            with open(fp, encoding="utf-8-sig") as f:
                assets = json.load(f)["Assets"]
            if not any(a.get("FileName") == nupkg for a in assets):
                fail("%s/%s" % (d, feed), "no asset names %s" % nupkg)
            if not any(a.get("Version") == v for a in assets):
                fail("%s/%s" % (d, feed), "no asset has Version %s" % v)
        except Exception as e:
            fail("%s/%s" % (d, feed), "unreadable (%s)" % type(e).__name__)

    # nupkg content
    np_ = os.path.join(root, d, nupkg)
    if not os.path.isfile(np_):
        continue
    try:
        z = zipfile.ZipFile(np_)
    except Exception as e:
        fail("%s/%s" % (d, nupkg), "not a zip (%s)" % type(e).__name__); continue
    with z:
        names = z.namelist()
        def find(base):
            hits = [n for n in names if n.split("/")[-1] == base and n.startswith("lib/")]
            return min(hits, key=len) if hits else None
        def read(n):
            if z.getinfo(n).file_size > MAX_MEMBER:
                fail("%s/%s:%s" % (d, nupkg, n), "member larger than %d MiB, not read" % (MAX_MEMBER >> 20))
                return None
            return z.read(n)
        exe = find("Histq.exe")
        if exe is None:
            fail("%s/%s" % (d, nupkg), "no Histq.exe under lib/")
        else:
            data = read(exe)
            if data is not None:
                m = pe_machine(data)
                if m != MACHINE[arch]:
                    fail("%s/%s:%s" % (d, nupkg, exe), "PE machine %s, expected 0x%04X" % ("0x%04X" % m if m is not None else "unreadable", MACHINE[arch]))
            core = exe[:-len("Histq.exe")] + "histq_ffi.dll"
            row = "%s/%s:%s" % (d, nupkg, core)
            data = read(core) if core in names else None
            if core not in names:
                fail(row, "missing")
            elif data is not None:
                m = pe_machine(data)
                if m != MACHINE[arch]:
                    fail(row, "PE machine %s, expected 0x%04X" % ("0x%04X" % m if m is not None else "unreadable", MACHINE[arch]))
                if not dev and core_hash.encode() not in data:
                    fail(row, "does not contain the Rust core hash %s of commit %s" % (core_hash, commit))
        main_dll = find("Histq.dll")
        if main_dll is None:
            fail("%s/%s" % (d, nupkg), "no Histq.dll under lib/")
        url16 = "HISTQ_UPDATE_URL".encode("utf-16-le")
        seen_url = False
        for n in names:
            low = n.lower()
            if not (n.startswith("lib/") and (low.endswith(".dll") or low.endswith(".exe"))):
                continue
            data = read(n)
            if data is None:
                continue
            row = "%s/%s:%s" % (d, nupkg, n)
            if n == main_dll and low.endswith(".dll"):
                m = pe_machine(data)
                if m not in (MACHINE[arch], 0x14C):  # a managed AnyCPU Histq.dll is 0x14C
                    fail(row, "PE machine %s, expected 0x%04X or 0x014C" % ("0x%04X" % m if m is not None else "unreadable", MACHINE[arch]))
            if url16 in data:
                seen_url = True
                if not dev:
                    fail(row, "holds the HISTQ_UPDATE_URL string (release mode)")
            if not dev:
                for s_ in FORBIDDEN:
                    if s_.encode("utf-8") in data or s_.encode("utf-16-le") in data:
                        fail(row, "holds QA type string %s" % s_)
        if dev and not seen_url:
            fail("%s/%s" % (d, nupkg), "HISTQ_UPDATE_URL string missing in every lib/ dll and exe (dev mode)")

if fails:
    print("\n".join(fails))
    print("check-release: %d failure(s) in %s (%s mode)" % (len(fails), root, "dev" if dev else "release"))
    sys.exit(1)
print("check-release: PASS %s %s (%s mode)" % (root, v, "dev" if dev else "release"))
PY
