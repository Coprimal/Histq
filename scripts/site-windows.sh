#!/usr/bin/env bash
# Flips the website to announce the Windows downloads (M13 Q1). Run it only after the shared release and the feed check passed
# (cf-ship-custom step A2): until then the live site must not link to Windows assets that may not exist yet.
#
# Usage: scripts/site-windows.sh [--site-dir <dir>]
#   <dir> defaults to website/ of this repo (tests run it on a temp copy). It never commits or pushes.
#
# Scheme: index.html, docs.html and privacy.html carry marker pairs
#     <!-- windows-flip:begin NAME -->  ...old content...  <!-- windows-flip:end NAME -->
#   The script replaces what is between a pair with the prepared Windows block below and turns the begin marker into
#     <!-- windows-flip:done NAME -->
#   so a second run finds no "begin" marker and changes nothing (idempotent, exit 0, no file written). The end marker stays.
#   Every file is read and validated first (each expected pair present exactly once, begin or done before end, no unknown
#   marker); only then is each changed file written to a temp file in its folder and moved over the original.
#   Any problem: a clear error, exit 1, no file touched. Bad usage: exit 2.
# Windows links: https://github.com/Coprimal/Histq/releases/latest/download/Histq-win-{x64,arm64}-Setup.exe
set -euo pipefail

SITE=""
if [ $# -eq 2 ] && [ "$1" = "--site-dir" ]; then
  SITE=$2
elif [ $# -ne 0 ]; then
  echo "usage: site-windows.sh [--site-dir <dir>]" >&2
  exit 2
fi
if [ -z "$SITE" ]; then
  SITE="$(cd "$(dirname "$0")/.." && pwd)/website"
fi
[ -d "$SITE" ] || { echo "site-windows: $SITE is not a directory" >&2; exit 1; }

python3 -I - "$SITE" <<'PY'
import os, re, sys, tempfile

site = sys.argv[1]
X64 = "https://github.com/Coprimal/Histq/releases/latest/download/Histq-win-x64-Setup.exe"
ARM = "https://github.com/Coprimal/Histq/releases/latest/download/Histq-win-arm64-Setup.exe"

# The prepared Windows blocks, per file and marker name. Indentation matches the page.
BLOCKS = {
    "index.html": {
        "headline": '            <h2 id="download-title">Native on macOS and Windows. Linux next.</h2>\n',
        "downloads": (
            '            <p class="brew">Windows 11: download the installer for <a href="%s">x64</a> or <a href="%s">ARM64</a>.'
            ' The build is unsigned for now, so SmartScreen may ask you to click "More info", then "Run anyway".</p>\n' % (X64, ARM)
        ),
        "platform": '              <li class="is-on">Windows 11, x64 and ARM64 <b>Available</b></li>\n',
    },
    "docs.html": {
        "windows-install": (
            '            <li><strong>Windows:</strong> download <a href="%s" target="_blank" rel="noopener noreferrer">Histq-win-x64-Setup.exe</a>'
            ' or <a href="%s" target="_blank" rel="noopener noreferrer">Histq-win-arm64-Setup.exe</a> (Windows on ARM) and run it.'
            ' It installs for your user, with no administrator prompt. The build is unsigned for now, so SmartScreen may show'
            ' "Windows protected your PC": click <strong>More info</strong>, then <strong>Run anyway</strong>.</li>\n'
            '            <li><strong>Windows requirements:</strong> Windows 11 on x64 or ARM64, and git 2.36 or later (Git for Windows).</li>\n' % (X64, ARM)
        ),
        "updates": (
            '            <li><strong>Updates:</strong> on macOS through Sparkle, on Windows through the release feed on GitHub (checked 10 seconds'
            ' after launch, then once a day; installed when you quit Histq, or at once from the Update button in the toolbar).'
            ' Check by hand with <strong>Histq › Check for Updates…</strong> on macOS or <strong>Help › Check for Updates…</strong> on Windows.</li>\n'
        ),
    },
    "privacy.html": {
        "updates": (
            '            <li><strong>Updates.</strong> On macOS, Sparkle reads the update feed (<code>appcast.xml</code>) from <code>histq.coprimal.dev</code>'
            ' (GitHub Pages) and downloads updates from GitHub Releases. On Windows, the app reads the list of Histq releases from'
            ' <code>api.github.com</code>, then the update feed (<code>releases.win-&lt;arch&gt;.json</code>) and the update package from GitHub Releases.'
            ' Each is a plain GET: no personal data is sent, and GitHub sees the request as any web server would.</li>\n'
        ),
    },
}

MARK = re.compile(r"^\s*<!-- windows-flip:(begin|done|end) (\S+) -->\s*$")
errors, writes = [], []

for fname, blocks in BLOCKS.items():
    path = os.path.join(site, fname)
    try:
        with open(path, encoding="utf-8", newline="") as f:
            lines = f.read().splitlines(keepends=True)
    except OSError:
        errors.append("%s: cannot read" % path)
        continue
    marks = {}  # name -> {"begin"/"done"/"end": [line index]}
    for i, line in enumerate(lines):
        m = MARK.match(line)
        if m:
            marks.setdefault(m.group(2), {}).setdefault(m.group(1), []).append(i)
    for name in marks:
        if name not in blocks:
            errors.append("%s: unknown marker name %s" % (fname, name))
    out = list(lines)
    # Replace from the bottom up so earlier indexes stay valid.
    plan = []
    for name in blocks:
        m = marks.get(name, {})
        starts = m.get("begin", []) + m.get("done", [])
        ends = m.get("end", [])
        if len(starts) != 1 or len(ends) != 1:
            errors.append("%s: marker pair %s is missing or unbalanced (%d start, %d end)" % (fname, name, len(starts), len(ends)))
        elif starts[0] > ends[0]:
            errors.append("%s: marker pair %s has its end before its begin" % (fname, name))
        elif "begin" in m:
            plan.append((starts[0], ends[0], name))
    for b, e, name in sorted(plan, reverse=True):
        out[b + 1:e] = [blocks[name]]
        out[b] = lines[b].replace("windows-flip:begin", "windows-flip:done")
    if plan:
        writes.append((path, "".join(out)))

if errors:
    for e in errors:
        print("site-windows: " + e, file=sys.stderr)
    sys.exit(1)

for path, text in writes:
    fd, tmp = tempfile.mkstemp(dir=os.path.dirname(path), prefix=".site-windows-")
    try:
        with os.fdopen(fd, "w", encoding="utf-8", newline="") as f:
            f.write(text)
        os.chmod(tmp, os.stat(path).st_mode & 0o7777)
        os.replace(tmp, path)
    except BaseException:
        if os.path.exists(tmp):
            os.unlink(tmp)
        raise
    print("site-windows: flipped %s" % os.path.basename(path))
if not writes:
    print("site-windows: already flipped, nothing to do")
PY
