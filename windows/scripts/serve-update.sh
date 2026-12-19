#!/usr/bin/env bash
# Serves a Velopack pack folder over HTTP to the Windows VM, for the update gates (M13 U1).
#
# Usage: windows/scripts/serve-update.sh <dir>
#   <dir> is the folder the app's HISTQ_UPDATE_URL points at: it holds releases.win-<arch>.json and the nupkg of
#   one arch, e.g. ~/Downloads/HistqRelease/0.0.2-dev/win-arm64. Files are served read-only.
#   Binds ONLY the VMPal bridge address (the Mac's bridgeN interface that carries 192.168.128.x), port 8765; never 0.0.0.0
#   or loopback. Refuses to start (exit 1) when no such interface exists. Stays in the foreground, prints the URL
#   (http://<bridge ip>:8765/ and the bridgeN interface), stops cleanly on SIGTERM or SIGINT. One line per request (time, method, path,
#   status) goes to ~/Downloads/HistqQA-probes/m13/u1/serve-<start time>.log, outside the repo.
set -euo pipefail

PORT=8765
if [ $# -ne 1 ] || [ ! -d "$1" ]; then
  echo "usage: serve-update.sh <dir>" >&2
  exit 2
fi
DIR=$(cd "$1" && pwd)

# Only a bridgeN interface counts: a LAN, Wi-Fi or VPN that happens to use 192.168.128.x must never be served.
BRIDGE=$(ifconfig 2>/dev/null | awk '/^[^ \t]/ {iface=$1; sub(/:$/, "", iface)} iface ~ /^bridge[0-9]+$/ && /^[ \t]+inet 192\.168\.128\./ {print iface, $2; exit}' || true)
if [ -z "$BRIDGE" ]; then
  echo "serve-update: no bridgeN interface carries 192.168.128.x (is the VMPal VM running?); refusing to start" >&2
  exit 1
fi
IFACE=${BRIDGE%% *}
BIND=${BRIDGE#* }

LOGDIR="$HOME/Downloads/HistqQA-probes/m13/u1"
mkdir -p "$LOGDIR"
LOG="$LOGDIR/serve-$(date +%Y%m%d-%H%M%S).log"

exec python3 -I - "$DIR" "$BIND" "$PORT" "$LOG" "$IFACE" <<'PY'
import sys, os, signal, time, urllib.parse
from http.server import ThreadingHTTPServer, SimpleHTTPRequestHandler

directory, bind, port, logpath, iface = sys.argv[1], sys.argv[2], int(sys.argv[3]), sys.argv[4], sys.argv[5]
root_real = os.path.realpath(directory)
logf = open(logpath, "a", buffering=1)

class Handler(SimpleHTTPRequestHandler):
    def __init__(self, *a, **kw):
        super().__init__(*a, directory=directory, **kw)
    def log_request(self, code="-", size="-"):
        # percent-encode everything outside printable ASCII so CR, LF or ESC cannot forge log lines
        safe = lambda t: urllib.parse.quote(str(t), safe="/?&=:;,+@!$'()*-._~%")
        logf.write("%s %s %s %s\n" % (time.strftime("%Y-%m-%dT%H:%M:%S%z"), safe(getattr(self, "command", "-")), safe(getattr(self, "path", "-")), code))
    def list_directory(self, path):
        self.send_error(404)
        return None
    def translate_path(self, path):
        p = super().translate_path(path)
        real = os.path.realpath(p)
        if real != root_real and not real.startswith(root_real + os.sep):
            return os.path.join(root_real, "__outside_root__", "x")  # never exists: 404
        return p
    def log_message(self, fmt, *args):
        pass
    def do_POST(self):
        self.send_error(405)
    do_PUT = do_DELETE = do_PATCH = do_POST

def stop(signum, frame):
    raise SystemExit(0)
signal.signal(signal.SIGTERM, stop)
signal.signal(signal.SIGINT, stop)

srv = ThreadingHTTPServer((bind, port), Handler)
print("serving %s at http://%s:%d/ on %s (log %s)" % (directory, bind, port, iface, logpath), flush=True)
try:
    srv.serve_forever()
finally:
    srv.server_close()
    logf.close()
PY
