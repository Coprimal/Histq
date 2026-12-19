#!/usr/bin/env bash
# Moves a Windows pack from the VM share into the repo and re-hashes it (M13).
#
# Usage: windows/scripts/fetch-release.sh <version>
#   Re-hashes ~/Downloads/HistqRelease/<version> (written by vm-build.sh -Pack) against build-info.json's sha256 map
#   and, only when all match, moves it to <repo>/release/windows/<version> (gitignored) (keys are paths relative
#   to the version folder, with backslashes). Exit 0 when all match, 1 on a missing or mismatching file, 2 on bad usage.
set -euo pipefail

if [ $# -ne 1 ] || ! [[ "$1" =~ ^[0-9][0-9A-Za-z._+-]*$ ]] || [[ "$1" == *..* ]]; then
  echo "usage: fetch-release.sh <version>" >&2
  exit 2
fi
V=$1
REPO=$(cd "$(dirname "$0")/../.." && pwd)
SRC="$HOME/Downloads/HistqRelease/$V"
DST="$REPO/release/windows/$V"

[ -d "$SRC" ] || { echo "fetch-release: $SRC not found" >&2; exit 1; }
[ ! -e "$DST" ] || { echo "fetch-release: $DST already exists; remove it first" >&2; exit 1; }

# Hash at the source first: a failed check leaves the pack where it was and the rerun is not blocked.
python3 -I - "$SRC" <<'PY'
import sys, os, json, hashlib
root = sys.argv[1]
try:
    with open(os.path.join(root, "build-info.json"), encoding="utf-8-sig") as f:
        info = json.load(f)
    expected = {k.replace("\\", "/"): v.lower() for k, v in info["sha256"].items()}
    for k in expected:
        if k.startswith("/") or ":" in k or ".." in k.split("/"):
            print("FAIL build-info.json: key %r is absolute or contains .." % k)
            sys.exit(1)
except SystemExit:
    raise
except Exception as e:
    print("FAIL build-info.json: unreadable (%s)" % type(e).__name__)
    sys.exit(1)
bad = 0
for rel, want in sorted(expected.items()):
    path = os.path.join(root, rel)
    if not os.path.isfile(path):
        print("FAIL %s: missing" % rel); bad += 1; continue
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    if h.hexdigest() != want:
        print("FAIL %s: sha256 mismatch" % rel); bad += 1
for dirpath, _, names in os.walk(root):
    for n in names:
        rel = os.path.relpath(os.path.join(dirpath, n), root).replace(os.sep, "/")
        if rel != "build-info.json" and rel not in expected:
            print("FAIL %s: not listed in build-info.json" % rel); bad += 1
if bad:
    sys.exit(1)
print("OK %d files match build-info.json (version %s, commit %s, clean %s)" % (len(expected), info.get("version"), info.get("commit"), info.get("clean")))
PY
mkdir -p "$REPO/release/windows"
mv "$SRC" "$DST"
echo "fetched to $DST"
