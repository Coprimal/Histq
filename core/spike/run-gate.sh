#!/usr/bin/env bash
# The go/no-go gate of the Rust core: builds the Rust slices, runs the Swift and C# harnesses, judges S1 to S11.
# Throwaway: goes away with core/spike/.
#
# Usage: core/spike/run-gate.sh --dry-run                 lists S1 to S11 with their thresholds, runs nothing
#        core/spike/run-gate.sh --build                   builds the slices and judges S1
#        core/spike/run-gate.sh --mac [S2 S4 ...]         builds, S1, then the Swift harness: S2 to S5, S7 to S11
#        WINVM=<vm id> core/spike/run-gate.sh --windows [S4 ...] [--win-repo <path>] [--win-file <path>]
#                                                         builds, S1, then the C# harness in the VM: S4 to S8, S10, S11,
#                                                         on arm64 and, emulated, on x64
#   --win-repo  the 1M-commit repo in the VM, C:\HistqQA\fx\big-1m when left out (fx-big-1m.zip, qa-data.sh)
#   --win-file  the 2 MB Swift file there, C:\HistqQA\fx\big-file\Sources\Big.swift when left out (fx-big-file.zip)
#
# One PASS or FAIL line per experiment (and architecture) on stdout. Exit 0: all passed, 1: one failed, 2: cannot run.
# The numbers come only from thresholds.json; there is no option to change one. --mac also runs the C# harness, when it
# is there: lines that start with INFO, which never change the exit code. --windows never starts, stops or takes over a
# VM; hold the lock of the Windows VM yourself.
#
# BUILD OUTPUT, core/out/spike/ (gitignored)
#   apple/                        libhistq_spike.a, histq_core.h, histq_spike.h (spike_start, spike_call) and
#                                 module.modulemap: one module, HistqCoreFFI, with both headers. Link the .a by path.
#   host/                         libhistq_spike.dylib, for the C# harness on this Mac
#   windows-arm64/, windows-x64/  histq_spike.dll. The script puts it beside the published CoreSpike.exe.
#   publish/                      the published C# harness
#   results/<time>/               verdict.txt; runs.jsonl, one line per run with the machine load at its start; and
#                                 stdout and stderr of each run
#   Each library folder has a build-info.txt, whose hash= is also the "hash" of hc_build_info().
#
# HARNESS PROTOCOL
#   Swift: core/spike/swift, product CoreSpike. C#: core/spike/dotnet/CoreSpike.csproj, net10.0, assembly CoreSpike.
#
#   CoreSpike --self-test         Needs no fixture. Exits non-zero on any problem, also when the peak memory of both
#                                 sides comes from one pid.
#   CoreSpike run <Sn> --side rust|native --mode <mode> [--repo <path>] [--file <path>] [--count <n>] [--size <n>]
#       One process measures one experiment, one mode, one side, once. rust = through the FFI, native = today's Swift or
#       C# code. This script starts 3 runs of each side, alternating, and judges the median. A count, an equality, a
#       leak or a worst time (S5) must hold in every run.
#
#   The last line of the output is one JSON object, with nothing behind it, not even on stderr. Diagnostics: stderr.
#     {"experiment":"S2","side":"rust","mode":"cg","pid":123,"started_ms":1798100000000,"core_hash":"...",
#      "metrics":{"rows":1000000,"total_ms":6100.5,...}}
#     started_ms: when this process started, Unix time, a whole number. core_hash: "hash" of hc_build_info(), on both
#     sides. Counts are whole numbers. More metrics are welcome: they stay in runs.jsonl and are not judged.
#   Exit 0 when it could measure, also when the numbers are bad. A crash, a run over run_limit_min, output that is not
#   that JSON, a missing metric, or two runs with one pid: the experiment FAILS and its other runs are not started.
#
#   A harness starts with the default action for SIGINT, SIGQUIT and SIGTERM.
#   Both sides use the git the app would use, with its read environment, and never write to --repo. Hashes and other
#   proofs are made after the clock stopped and the peak was read. A child process a harness starts must end by itself
#   within 5 minutes, because a harness that hangs is killed alone.
#
#   Times are in ms (S11: us), fractions allowed. "Sides: rust" means that no native run is asked for.
#
#   S2  --repo; modes cg (1M commits, commit-graph), no-cg (the same without), 50k. Sides: both. Swift only.
#       Order by date, colors by branch. The clock runs from the start of the read until the complete log is there.
#       rust: the version with "complete":true. native: the arrays of Commit and GraphRow and the index hash -> row.
#         rows        commits
#         total_ms    that time
#         index_ms, layout_ms    rust only: index_us and layout_us of the final event, / 1000
#         peak_mb     the process's lifetime peak of its physical footprint (proc_pid_rusage, RUSAGE_INFO_V4,
#                     ri_lifetime_max_phys_footprint), in MiB, read right after the clock stopped, all of the log alive
#         rows_hash   SHA-256 over every row in order: hash, parents, author name, email and time, committer time,
#                     subject, lane, width, color, and each segment of top and bottom with all its fields. One function
#                     for both sides; rust reads its rows with hc_log_rows.
#   S3  has no runs of its own: peak_mb of S2's cg and no-cg runs.
#   S4  --repo --count 10000 --size 60; modes finished, streaming. Sides: rust.
#       One read = hc_log_rows at a random offset plus turning its rows into the host's own values.
#       finished: on the complete version. streaming: on the first page, while the rest still streams in.
#         reads        finished reads; in streaming only those that ended before the complete version came
#         window_rows  the rows each read got; the smallest one
#         p95_ms       of the single reads
#         first_page_changes    streaming only: rows of the first page that differ, in anything S2's rows_hash covers,
#                     when they are read again after the end, from the first page's handle and from the complete version
#   S5  --count 1000; modes interrupt, interrupt-ignored, kill_tree (Windows: only kill_tree). Sides: rust.
#       Each round starts a git (or a stand-in program) with a background child, waits until both run, and cancels.
#       interrupt: git ends on SIGINT. interrupt-ignored: git ignores SIGINT; up to 50 rounds at a time.
#         rounds       rounds done. Stop after the first hang.
#         hangs        rounds without a final event 30 s after the cancel
#         wrong_errors rounds that did not end with the native cancel error (CancellationError,
#                      OperationCanceledException), as a caller of the facade would get it
#         left         rounds with a process still there 5 s after the final event: git; for kill_tree also its child
#         max_ms       the slowest round, from the cancel until the error is there and those processes are gone
#   S6  --count 1000; modes host-killed, on-started. Sides: rust. Windows only.
#       host-killed: the harness starts itself a second time as the host, which runs a long git with a child under the
#       job object and is then killed (TerminateProcess).
#         git_ran      true when git and its child were seen running just before the kill
#         left         processes of that git still there 5 s after the kill
#       on-started: git --version with report_start, one after another; the callback looks the process up as onStarted
#       does. In every second run it first waits until git has exited.
#         runs, reported (the callback got a process it could use), failed (any error), early_exits (looked up too late)
#   S7  --count 10000; modes pulls (both sides), stream-cancel (both sides), tokens (rust).
#       pulls: github.pulls over 3 pages from the stub. stream-cancel: ai.stream from a stub whose body never ends,
#       cancelled at the 5th text. tokens: token.loop.
#         result_hash     pulls: the native pull request values. stream-cancel: the first 5 texts.
#         requests        pulls, stream-cancel: HTTP requests the stub got
#         native_cancel   stream-cancel: true when the caller got the native cancel error
#         stream_stopped  stream-cancel: true when the stub's body stopped within 5 s and nothing came after the error
#         token_callbacks tokens: how often the host was asked for a token
#         leaked          rust, every mode: contexts, callbacks, bodies and handles of the host still alive at the end
#   S8  --file; mode line. Sides: both. One untimed pass over the file, then one timed pass; rust: one syntax.line call
#       per line, tokens turned into the host's own.
#         scan_ms, result_hash (every line's end state and tokens)
#   S9  --repo; mode records. Sides: both. Swift only. rust: log.commits into the host's own Commit values, their hashes
#       and parents to graph.append, its answer into GraphRow values, and the index. native: as S2.
#         rows, total_ms, rows_hash as in S2
#   S10 --repo; mode stream. Sides: both. The log's git command, one NUL-ended record per commit. rust: git.stream, cut
#       into records by the host; native: today's runner. Both into the same, today's parser.
#         lines        records parsed
#         total_ms     from the start until the last commit value is there
#         result_hash  every field of every commit
#   S11 --count 100000 --size 200; mode echo. Sides: rust. 1,000 untimed calls, then each call timed alone: write the
#       request {"echo":{"text":...}} of --size bytes, spike_call, read the reply, hc_free.
#         calls, message_bytes (of one request), p95_us
#
# Test hook: HISTQ_GATE_FAKE=<program> takes the place of the Swift harness for --mac, HISTQ_GATE_FAKE_LIMIT_S=<n> then
# shortens the time limit. Every line and the results folder say FAKE, and the exit code is never 0 (3 = all passed).
set -euo pipefail

die() { echo "run-gate.sh: $*" >&2; exit 2; }
note() { echo "run-gate.sh: $*" >&2; }
usage() {
  echo "usage: run-gate.sh --dry-run | --build | --mac [S1 ... S11]" >&2
  echo "       WINVM=<vm id> run-gate.sh --windows [S1 ... S11] [--win-repo <path>] [--win-file <path>]" >&2
  exit 2
}

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd -P)"
cd "$ROOT"
THRESHOLDS=core/spike/thresholds.json
OUT=core/out/spike
DOTNET="$HOME/.dotnet/dotnet"
STAMP="$(date +%Y%m%d-%H%M%S)-$$"

MODE="" WANTED=""
WIN_REPO='C:\HistqQA\fx\big-1m'
WIN_FILE='C:\HistqQA\fx\big-file\Sources\Big.swift'
while [ $# -gt 0 ]; do
  case "$1" in
    --dry-run | --build | --mac | --windows) [ -z "$MODE" ] || usage; MODE="${1#--}" ;;
    --win-repo) [ $# -ge 2 ] || usage; WIN_REPO="$2"; shift ;;
    --win-file) [ $# -ge 2 ] || usage; WIN_FILE="$2"; shift ;;
    S[1-9] | S10 | S11) WANTED="$WANTED $1" ;;
    *) usage ;;
  esac
  shift
done
case "$MODE" in
  mac) ALL="S1 S2 S3 S4 S5 S7 S8 S9 S10 S11" ;;
  windows) ALL="S1 S4 S5 S6 S7 S8 S10 S11" ;;
  dry-run | build) ALL="" ;;
  *) usage ;;
esac
for experiment in $WANTED; do
  case " $ALL " in *" $experiment "*) ;; *) die "--$MODE does not run $experiment" ;; esac
done
WANTED="${WANTED:-$ALL}"
# wants S4 S10: is one of them asked for?
wants() {
  local experiment
  for experiment in "$@"; do case " $WANTED " in *" $experiment "*) return 0 ;; esac; done
  return 1
}
FAKE="${HISTQ_GATE_FAKE:-}"
[ -z "$FAKE" ] || [ "$MODE" = mac ] || die "HISTQ_GATE_FAKE is only for --mac"

# --- cleanup ---------------------------------------------------------------------------------------------------------

TMP="" JUDGE_PID="" GUEST_DIRTY=0
# shellcheck disable=SC2329 # the traps call them
cleanup() {
  [ "$GUEST_DIRTY" -eq 0 ] || remove_from_guest || note "could not remove $GUEST and Downloads\\$ZIP in the VM"
  [ -z "$TMP" ] || rm -rf "$TMP"
}
# The judge kills the one harness it runs.
# shellcheck disable=SC2329
stop() {
  trap '' INT TERM
  if [ -n "$JUDGE_PID" ]; then
    kill "$JUDGE_PID" 2>/dev/null || true
    wait "$JUDGE_PID" || true
  fi
  exit "$1"
}
trap cleanup EXIT
trap 'stop 130' INT
trap 'stop 143' TERM

# --- measure and judge -----------------------------------------------------------------------------------------------

# judge list
# judge s1 <results> <measured values as JSON>
# judge run <results> --label L --platform mac|windows --hash H [--info] [--repo <mode>=<path>]... --file F
#           --experiments "S2 S4" -- <harness command...>       @LIMIT@ in it becomes the time limit, "10m"
# Exit 0: all passed. 1: one failed. 2: could not judge.
judge() {
  local status=0
  # In the background, so that a signal to this script is handled at once.
  python3 -I - "$THRESHOLDS" "$FAKE" "${HISTQ_GATE_FAKE_LIMIT_S:-}" "$@" <<'PY' &
import argparse, json, math, os, signal, statistics, subprocess, sys, time

THRESHOLDS, FAKE, FAKE_LIMIT_S, ACTION = sys.argv[1:5]
ARGUMENTS = sys.argv[5:]
BOTH, RUST = ("rust", "native"), ("rust",)
LOG = ("cg", "no-cg")


class Broken(Exception):
    """An experiment that could not be measured: a FAIL."""


def is_number(value):
    return type(value) in (int, float) and math.isfinite(value)


def default_signals():
    """A shell starts background jobs with these ignored, and git would inherit that: no interrupt would end it (S5)."""
    for number in (signal.SIGINT, signal.SIGQUIT, signal.SIGTERM):
        signal.signal(number, signal.SIG_DFL)


# --- what is measured ---

def modes(experiment, platform):
    """Mode -> the sides that run it."""
    return {
        "S2": {"cg": BOTH, "no-cg": BOTH, "50k": BOTH},
        "S4": {"finished": RUST, "streaming": RUST},
        "S5": {"kill_tree": RUST} if platform == "windows" else
              {"interrupt": RUST, "interrupt-ignored": RUST, "kill_tree": RUST},
        "S6": {"host-killed": RUST, "on-started": RUST},
        "S7": {"pulls": BOTH, "stream-cancel": BOTH, "tokens": RUST},
        "S8": {"line": BOTH},
        "S9": {"records": BOTH},
        "S10": {"stream": BOTH},
        "S11": {"echo": RUST},
    }[experiment]


# The limits a harness is told, as --count and --size.
COUNT = {"S4": "reads_exactly", "S5": "rounds_exactly", "S6": "runs_exactly", "S7": "token_callbacks_exactly",
         "S11": "calls_exactly"}
SIZE = {"S4": "window_rows_exactly", "S11": "message_bytes_exactly"}

# For each limit, what is compared with it: mode -> (values that must all hold, remark). `r` is a Runs. The keys must
# be those of thresholds.json, so no limit can be missing or stay unjudged. S1 is measured by the shell part.
CHECKS = {
    "S1": dict.fromkeys(["outputs_linked_exactly", "machine_arm64_exactly", "machine_x64_exactly",
                         "vc_runtime_imports_exactly", "missing_exports_exactly"]),
    "S2": {
        "commits_exactly": lambda r: r.each("rows", *LOG),
        "total_ratio_max": lambda r: r.ratio("total_ms", *LOG),
        "index_layout_ms_max": lambda r: r.median(["index_ms", "layout_ms"], *LOG),
        "small_commits_exactly": lambda r: r.each("rows", "50k"),
        "small_total_ms_below": lambda r: r.median(["total_ms"], "50k"),
        "rows_equal_exactly": lambda r: r.same("rows_hash", *LOG, "50k"),
    },
    "S3": {"peak_ratio_max": lambda r: r.ratio("peak_mb", *LOG)},
    "S4": {
        "reads_exactly": lambda r: r.each("reads", "finished", "streaming"),
        "window_rows_exactly": lambda r: r.each("window_rows", "finished", "streaming"),
        "p95_ms_max": lambda r: r.median(["p95_ms"], "finished", "streaming"),
        "first_page_changes_exactly": lambda r: r.each("first_page_changes", "streaming"),
    },
    "S5": {
        "rounds_exactly": lambda r: r.each("rounds", *r.modes),
        "hangs_exactly": lambda r: r.each("hangs", *r.modes),
        "wrong_errors_exactly": lambda r: r.each("wrong_errors", *r.modes),
        "left_exactly": lambda r: r.each("left", *r.modes),
        "interrupt_ms_max": lambda r: r.each("max_ms", *[mode for mode in r.modes if mode != "kill_tree"]),
        "kill_tree_ms_max": lambda r: r.each("max_ms", "kill_tree"),
    },
    "S6": {
        "git_ran_exactly": lambda r: r.each("git_ran", "host-killed"),
        "left_exactly": lambda r: r.each("left", "host-killed"),
        "runs_exactly": lambda r: r.each("runs", "on-started"),
        "reported_exactly": lambda r: r.each("reported", "on-started"),
        "failed_exactly": lambda r: r.each("failed", "on-started"),
        "early_exits_above": lambda r: r.each("early_exits", "on-started"),
    },
    "S7": {
        "results_equal_exactly": lambda r: r.same("result_hash", "pulls", "stream-cancel"),
        "requests_equal_exactly": lambda r: r.same("requests", "pulls", "stream-cancel"),
        "native_cancel_exactly": lambda r: r.each("native_cancel", "stream-cancel"),
        "stream_stopped_exactly": lambda r: r.each("stream_stopped", "stream-cancel"),
        "token_callbacks_exactly": lambda r: r.each("token_callbacks", "tokens"),
        "leaked_exactly": lambda r: r.each("leaked", *r.modes),
    },
    "S8": {
        "time_ratio_max": lambda r: r.ratio("scan_ms", "line"),
        "results_equal_exactly": lambda r: r.same("result_hash", "line"),
    },
    "S9": {
        "commits_exactly": lambda r: r.each("rows", "records"),
        "total_ratio_max": lambda r: r.ratio("total_ms", "records"),
        "results_equal_exactly": lambda r: r.same("rows_hash", "records"),
    },
    "S10": {
        "lines_exactly": lambda r: r.each("lines", "stream"),
        "total_ratio_max": lambda r: r.ratio("total_ms", "stream"),
        "results_equal_exactly": lambda r: r.same("result_hash", "stream"),
    },
    "S11": {
        "calls_exactly": lambda r: r.each("calls", "echo"),
        "message_bytes_exactly": lambda r: r.each("message_bytes", "echo"),
        "p95_us_max": lambda r: r.median(["p95_us"], "echo"),
    },
}

OPERATORS = {
    "exactly": ("=", lambda value, limit: value == limit),
    "max": ("<=", lambda value, limit: value <= limit),
    "below": ("<", lambda value, limit: value < limit),
    "above": (">", lambda value, limit: value > limit),
}


class Harness:
    def __init__(self, options, table):
        self.options, self.table, self.done = options, table, {}
        self.repos = dict(repo.split("=", 1) for repo in options.repo)

    def runs(self, experiment, mode):
        """Side -> the metrics of its runs. Measured once: S3 reads the runs of S2."""
        key = (experiment, mode)
        if key not in self.done:
            try:
                self.done[key] = self.measure(experiment, mode)
            except Broken as problem:
                self.done[key] = problem
        if isinstance(self.done[key], Broken):
            raise self.done[key]
        return self.done[key]

    def measure(self, experiment, mode):
        sides = modes(experiment, self.options.platform)[mode]
        result, seen = {side: [] for side in sides}, set()
        for run in range(1, self.table["runs"] + 1):
            for side in sides:
                metrics, process = self.run(experiment, mode, side, run)
                if process in seen:
                    raise Broken(f"{mode} {side} run {run}: a second run with pid {process[0]}")
                seen.add(process)
                result[side].append(metrics)
        return result

    def run(self, experiment, mode, side, run):
        """One harness process. Gives its metrics and what tells it from other processes."""
        table, options = self.table[experiment], self.options
        limit = table["run_limit_min"] * 60
        if FAKE and FAKE_LIMIT_S:
            limit = float(FAKE_LIMIT_S)
        command = [part.replace("@LIMIT@", f"{table['run_limit_min']}m") for part in options.command]
        command += ["run", experiment, "--side", side, "--mode", mode]
        if experiment in ("S2", "S4", "S9", "S10"):
            command += ["--repo", self.repos[mode if experiment == "S2" else "cg"]]
        if experiment == "S8":
            command += ["--file", options.file]
        for option, limits in (("--count", COUNT), ("--size", SIZE)):
            if experiment in limits:
                command += [option, str(table["limits"][limits[experiment]])]

        name = f"{options.label}-{experiment}-{mode}-{side}-{run}"
        output = os.path.join(options.results, name)
        record = {"label": options.label, "experiment": experiment, "mode": mode, "side": side, "run": run,
                  "fake": bool(FAKE), "info": options.info, "time": time.strftime("%Y-%m-%dT%H:%M:%S%z"),
                  "load": [round(load, 2) for load in os.getloadavg()], "command": command}
        began, answer, problem = time.monotonic(), None, None
        try:
            answer = self.answer(command, output, limit, record)
        except Broken as broken:
            problem = record["problem"] = str(broken)
        record.update(seconds=round(time.monotonic() - began, 3), answer=answer)
        with open(os.path.join(options.results, "runs.jsonl"), "a") as file:
            file.write(json.dumps(record) + "\n")
        print(f"  {name}: {problem or 'measured'}, {record['seconds']} s, load {record['load'][0]}", file=sys.stderr)
        if problem:
            raise Broken(f"{mode} {side} run {run}: {problem} (see {output}.err)")
        # Windows may give a pid again at once, so the start time belongs to it there.
        started = answer["started_ms"] if options.platform == "windows" else None
        return answer["metrics"], (answer["pid"], started)

    def answer(self, command, output, limit, record):
        is_local = self.options.platform == "mac"
        # Files, not pipes: a child that outlives a killed harness would keep a pipe open.
        with open(output + ".out", "wb") as out, open(output + ".err", "wb") as err:
            try:
                process = subprocess.Popen(command, stdin=subprocess.DEVNULL, stdout=out, stderr=err,
                                           preexec_fn=default_signals)
            except OSError as error:
                raise Broken(f"cannot start: {error}")
            try:
                # VMPal ends a harness in the VM at the limit; a minute later its connection must be gone too.
                code = record["exit_code"] = process.wait(limit if is_local else limit + 60)
            except subprocess.TimeoutExpired:
                raise Broken(f"hang: still running after {limit:g} s, killed")
            finally:
                if process.poll() is None:
                    process.kill()
                    process.wait()
        if code != 0:
            hint = {124: " (over the time limit)", 125: " (VMPal could not run it)"}.get(code, "")
            raise Broken(f"exit code {code}{'' if is_local else hint}")

        def refuse(constant):
            raise ValueError(constant)
        try:
            with open(output + ".out", encoding="utf-8") as file:
                answer = json.loads(file.read().rstrip().rpartition("\n")[2], parse_constant=refuse)
        except ValueError:
            raise Broken("the last line of its output is not JSON")
        if not isinstance(answer, dict) or not isinstance(answer.get("metrics"), dict):
            raise Broken("the JSON has no metrics")
        for key in ("experiment", "side", "mode"):
            if answer.get(key) != record[key]:
                raise Broken(f"asked for {key} {record[key]}, got {answer.get(key)}")
        for key in ("pid", "started_ms"):
            if type(answer.get(key)) is not int:
                raise Broken(f"the JSON has no {key}")
        if answer.get("core_hash") != self.options.hash:
            raise Broken(f"it runs with core {answer.get('core_hash')}, built was {self.options.hash}")
        if is_local and answer["pid"] != process.pid:
            raise Broken(f"it reports pid {answer['pid']}, but its process was {process.pid}")
        return answer


class Runs:
    """The runs of one experiment, as CHECKS reads them. A metric that is not there is a Broken."""

    def __init__(self, harness, experiment):
        self.harness, self.experiment = harness, "S2" if experiment == "S3" else experiment
        self.modes = modes(self.experiment, harness.options.platform)

    def values(self, metric, mode, side):
        values = [metrics.get(metric) for metrics in self.harness.runs(self.experiment, mode)[side]]
        if any(value is None or value == "" for value in values):
            raise Broken(f"{mode} {side}: no metric {metric}")
        return values

    def numbers(self, metric, mode, side):
        values = self.values(metric, mode, side)
        if not all(is_number(value) and value >= 0 for value in values):
            raise Broken(f"{mode} {side}: {metric} is {values}")
        return values

    def each(self, metric, *of):
        """The value of every rust run."""
        return {mode: (self.values(metric, mode, "rust"), "") for mode in of}

    def median(self, metrics, *of):
        """The median of the rust runs, each the sum of `metrics`."""
        return {mode: ([statistics.median(map(sum, zip(*[self.numbers(metric, mode, "rust") for metric in metrics])))],
                       "") for mode in of}

    def ratio(self, metric, *of):
        """The median of the rust runs / that of the native ones."""
        result = {}
        for mode in of:
            rust, native = [statistics.median(self.numbers(metric, mode, side)) for side in BOTH]
            if native == 0 or rust == 0:
                raise Broken(f"{mode}: {metric} is 0")
            result[mode] = ([rust / native], f" ({rust:g} / {native:g})")
        return result

    def same(self, metric, *of):
        """Whether every run of both sides has the same value."""
        def distinct(mode):
            return {json.dumps(value) for side in BOTH for value in self.values(metric, mode, side)}
        return {mode: ([len(distinct(mode)) == 1], "") for mode in of}


# --- thresholds ---

def fatal(message):
    print(f"run-gate.sh: {message}", file=sys.stderr)
    sys.exit(2)


def split(key):
    """total_ratio_max -> total_ratio, max"""
    return key.rpartition("_")[::2]


def load(path):
    """thresholds.json, with exactly the keys that are judged."""
    try:
        with open(path, encoding="utf-8") as file:
            table = json.load(file)
    except (OSError, ValueError) as error:
        fatal(f"{path}: {error}")

    def expect(where, found, keys):
        if type(found) is not dict or set(found) != set(keys):
            found = found if type(found) is dict else {}
            missing, unknown = sorted(set(keys) - set(found)), sorted(set(found) - set(keys))
            fatal(f"{path}: {where}: missing {missing}, unknown {unknown}")
    expect("top level", table, ["runs", *CHECKS])
    whole = [table["runs"]]
    for experiment, checks in CHECKS.items():
        fields = ["what", "limits", "if_it_fails"] + (["run_limit_min"] if experiment != "S1" else [])
        expect(experiment, table[experiment], fields)
        expect(f"{experiment}.limits", table[experiment]["limits"], checks)
        whole += [table[experiment]["run_limit_min"]] if experiment != "S1" else []
        for key, limit in table[experiment]["limits"].items():
            if limit is None or split(key)[1] != "exactly" and not is_number(limit):
                fatal(f"{path}: {experiment}.{key} is not a number")
    if not all(type(number) is int and number > 0 for number in whole):
        fatal(f"{path}: runs and run_limit_min must be whole numbers over 0")
    return table


def show(value):
    return str(value).lower() if type(value) is bool else f"{value:g}" if type(value) is float else str(value)


def verdict(limits, measured):
    """`measured` gives, for a limit's key, what CHECKS describes. Whether all limits hold, and the text."""
    passed, parts = True, []
    for key, limit in limits.items():
        name, operator = split(key)
        sign, holds = OPERATORS[operator]
        try:
            found = measured(key)
            for mode, (values, _) in found.items():
                # In Python True == 1.
                fits = (lambda value: type(value) is type(limit)) if operator == "exactly" else is_number
                if not all(map(fits, values)):
                    raise Broken(f"{mode}: {name} is {values}")
        except Broken as problem:
            passed = False
            parts.append(str(problem))
            break
        texts = []
        for mode, (values, remark) in found.items():
            bad = [value for value in values if not holds(value, limit)]
            passed = passed and not bad
            worst = (bad or values)[0] if operator == "exactly" else (min if operator == "above" else max)(values)
            # In full, so that a value just over the limit does not look like it.
            text = f"{worst if type(worst) is float else show(worst)} FAILS" if bad else show(worst)
            texts.append((mode, text + remark))
        if len({text for _, text in texts}) == 1:
            texts = [("", texts[0][1])]
        text = ", ".join(f"{mode} {text}".strip() for mode, text in texts) or "not on this platform"
        parts.append(f"{name} {text} [{sign} {show(limit)}]")
    return passed, "; ".join(parts)


def report(experiment, table, results, label, passed, text, info=False):
    words = [FAKE and "FAKE", "INFO, not the gate:" if info else "", "PASS" if passed else "FAIL", experiment, label]
    line = f"{' '.join(filter(None, words))}: {text}. If it fails: {table[experiment]['if_it_fails']}"
    print(line, flush=True)
    with open(os.path.join(results, "verdict.txt"), "a") as file:
        file.write(line + "\n")


def main():
    table = load(THRESHOLDS)
    if ACTION == "list":
        for experiment in CHECKS:
            limits = "; ".join(f"{split(key)[0]} {OPERATORS[split(key)[1]][0]} {show(limit)}"
                               for key, limit in table[experiment]["limits"].items())
            print(f"{experiment:4}{table[experiment]['what']}\n    {limits}\n"
                  f"    if it fails: {table[experiment]['if_it_fails']}")
        print(f"Median of {table['runs']} runs; counts, equality, leaks and S5's times must hold in every run.")
        return 0
    if ACTION == "s1":
        results, measured = ARGUMENTS[0], json.loads(ARGUMENTS[1])
        passed, text = verdict(table["S1"]["limits"], lambda key: {"": ([measured[split(key)[0]]], "")})
        report("S1", table, results, "", passed, text)
        return 0 if passed else 1

    parser = argparse.ArgumentParser()
    parser.add_argument("results")
    for option in ("--label", "--platform", "--hash", "--file", "--experiments"):
        parser.add_argument(option, required=True)
    parser.add_argument("--repo", action="append", default=[])
    parser.add_argument("--info", action="store_true")
    end = ARGUMENTS.index("--")
    options = parser.parse_args(ARGUMENTS[:end])
    options.command = ARGUMENTS[end + 1:]
    harness, failed = Harness(options, table), False
    for experiment in options.experiments.split():
        runs = Runs(harness, experiment)
        passed, text = verdict(table[experiment]["limits"], lambda key: CHECKS[experiment][key](runs))
        report(experiment, table, options.results, options.label, passed, text, options.info)
        failed = failed or not passed
    return 1 if failed else 0


# So that the harness is killed on the way out.
signal.signal(signal.SIGTERM, lambda *_: sys.exit(143))
try:
    status = main()
except Exception:
    # Python would exit with 1, which means a FAIL.
    import traceback
    traceback.print_exc()
    status = 2
sys.exit(status)
PY
  JUDGE_PID=$!
  wait "$JUDGE_PID" || status=$?
  JUDGE_PID=""
  return $status
}

FAILED=0
# judged <judge arguments...>: remembers a FAIL, and stops when the judge itself failed.
judged() {
  local status=0
  judge "$@" || status=$?
  case $status in 0) ;; 1) FAILED=1 ;; *) die "the judge failed ($status)" ;; esac
}

if [ "$MODE" = dry-run ]; then
  judge list
  exit 0
fi

# --- build (as scripts/build-core.sh does) ---------------------------------------------------------------------------

[ "$(uname -s)" = Darwin ] || die "runs on a Mac only"
# Before the build: every threshold there, nothing misspelled.
judge list >/dev/null || die "$THRESHOLDS is not usable"

unset CARGO_TARGET_DIR CARGO_BUILD_TARGET_DIR
config=.cargo/config.toml
[ -f "$config" ] || die "$config is missing: copy $config.example (see CONTRIBUTING.md)"
TARGET_DIR="$(sed -nE "s/^[[:space:]]*target-dir[[:space:]]*=[[:space:]]*[\"']([^\"']+)[\"'].*/\1/p" "$config")"
case "$TARGET_DIR" in /Volumes/?*/?*) ;; *) die "target-dir in $config is not on a /Volumes/<name>" ;; esac
volume="${TARGET_DIR#/Volumes/}"
volume="/Volumes/${volume%%/*}"
# A folder left behind by an unplugged disk is on the same device as /Volumes itself.
[ -d "$volume" ] && [ "$(/usr/bin/stat -f %d "$volume")" != "$(/usr/bin/stat -f %d /Volumes)" ] ||
  die "the SSD volume $volume of $config is not mounted"
export CARGO_TARGET_DIR="$TARGET_DIR" XWIN_CACHE_DIR="${TARGET_DIR%/*}/xwin-cache" XWIN_ACCEPT_LICENSE=1
CARGO_DIR="${CARGO_HOME:-$HOME/.cargo}"
export PATH="$CARGO_DIR/bin:$PATH:/opt/homebrew/opt/llvm/bin"
command -v cargo >/dev/null || die "cargo not found: install rustup"
command -v llvm-readobj >/dev/null || die "llvm-readobj not found: brew install llvm"
MACOSX_DEPLOYMENT_TARGET="$(sed -nE 's/^ *macOS: "([0-9.]+)".*/\1/p' project.yml)"
[ -n "$MACOSX_DEPLOYMENT_TARGET" ] || die "found no macOS deployment target in project.yml"

HEADER=core/histq-ffi/include/histq_core.h
FUNCTIONS="$(sed -nE 's/^[a-z][a-z0-9_ ]*[ *](hc_[a-z_]+)\(.*/\1/p' "$HEADER")"
[ -n "$FUNCTIONS" ] || die "found no function in $HEADER"
FUNCTIONS="$FUNCTIONS spike_start spike_call"

# Only what the library is made of, so that work on a harness does not change it.
HISTQ_CORE_HASH="$(git ls-files --cached --others --exclude-standard -- core/histq-core core/histq-ffi core/spike/rust \
  Cargo.toml Cargo.lock rust-toolchain.toml |
  LC_ALL=C sort -u | tr '\n' '\0' | xargs -0 shasum | shasum | cut -d' ' -f1)"
HISTQ_CORE_RUSTC="$(rustc --version)"
export HISTQ_CORE_HASH HISTQ_CORE_RUSTC HISTQ_CORE_CLEAN=false

TMP="$(mktemp -d)"
RESULTS="$OUT/results/$STAMP"
[ -z "$FAKE" ] || RESULTS="$RESULTS-FAKE"
mkdir -p "$RESULTS"
cp "$THRESHOLDS" "$RESULTS/"

# What S1 is judged by.
LINKED=0 MACHINE_ARM64=none MACHINE_X64=none CRT_IMPORTS=0 MISSING_EXPORTS=0

# compile <triple> <extra rustc flag>
compile() {
  local flags
  flags="--remap-path-prefix=$ROOT=histq"$'\x1f'"--remap-path-prefix=$CARGO_DIR=cargo"$'\x1f'"$2"
  case "$1" in
    # The C runtime's debug files are not in the xwin cache: one warning per object file.
    *-windows-msvc)
      CARGO_ENCODED_RUSTFLAGS="$flags"$'\x1f'"-Clink-arg=/IGNORE:4099" \
        cargo xwin build --release --locked -p histq-spike --target "$1" >&2
      ;;
    *) CARGO_ENCODED_RUSTFLAGS="$flags" cargo build --release --locked -p histq-spike --target "$1" >&2 ;;
  esac
}

# collect <folder> <triple> <file>: replaces only that folder.
collect() {
  mkdir -p "$OUT/$1"
  cp "$TARGET_DIR/$2/release/$3" "$OUT/$1/"
  printf 'hash=%s\nrustc=%s\n' "$HISTQ_CORE_HASH" "$HISTQ_CORE_RUSTC" >"$OUT/$1/build-info.txt"
}

# count_missing <exported names, one per line>
count_missing() {
  local name
  for name in $FUNCTIONS; do
    grep -qx "$name" <<<"$1" || { note "missing export: $name"; MISSING_EXPORTS=$((MISSING_EXPORTS + 1)); }
  done
}

build_mac() {
  local triple=aarch64-apple-darwin name
  note "building $OUT/apple and $OUT/host"
  rm -rf "$OUT/apple" "$OUT/host"
  compile "$triple" "-Clink-arg=-Wl,-install_name,@rpath/libhistq_spike.dylib" || {
    note "the build for $triple failed"
    return
  }
  collect host "$triple" libhistq_spike.dylib
  collect apple "$triple" libhistq_spike.a
  cp "$HEADER" "$OUT/apple/"
  cat >"$OUT/apple/histq_spike.h" <<'H'
/* Written by core/spike/run-gate.sh. hc_start and hc_call with the ops of core/spike/rust/src/lib.rs on top. */
#ifndef HISTQ_SPIKE_H
#define HISTQ_SPIKE_H

#include "histq_core.h"

#pragma clang assume_nonnull begin
uint64_t spike_start(const hc_message *request, hc_event_callback HC_NULLABLE callback HC_SENDABLE,
                     void *HC_NULLABLE context);
int32_t spike_call(const hc_message *request, hc_message *reply);
#pragma clang assume_nonnull end

#endif
H
  cat >"$OUT/apple/module.modulemap" <<'M'
module HistqCoreFFI {
    header "histq_core.h"
    header "histq_spike.h"
    export *
}
M
  LINKED=$((LINKED + 1))
  count_missing "$(nm -gU "$OUT/host/libhistq_spike.dylib" | awk '{ print substr($3, 2) }')"

  # cargo does not link a static library: a small program with every function in it does.
  {
    printf '#include "histq_spike.h"\nconst void *all[] = {\n'
    for name in $FUNCTIONS; do printf '(const void *)%s,\n' "$name"; done
    printf '};\nint main(void) { return !all[0] || hc_abi_version() != HC_ABI_VERSION; }\n'
  } >"$TMP/link.c"
  if xcrun clang -I "$OUT/apple" "$TMP/link.c" "$OUT/apple/libhistq_spike.a" -o "$TMP/link" >&2 && "$TMP/link"; then
    LINKED=$((LINKED + 1))
  else
    note "a program with libhistq_spike.a does not link or run"
  fi
}

# build_windows <arch> <triple>
build_windows() {
  local out="$OUT/windows-$1" dump machine imports
  note "building $out"
  rm -rf "$out"
  compile "$2" "-Ctarget-feature=+crt-static" || {
    note "the build for $2 failed"
    return
  }
  collect "windows-$1" "$2" histq_spike.dll
  LINKED=$((LINKED + 1))
  dump="$(llvm-readobj --file-headers --coff-exports --coff-imports "$out/histq_spike.dll")" ||
    die "cannot read $out/histq_spike.dll"
  machine="$(sed -nE 's/^ *Machine: .*\((0x[0-9A-Fa-f]+)\).*/\1/p' <<<"$dump")"
  case "$1" in arm64) MACHINE_ARM64="$machine" ;; x64) MACHINE_X64="$machine" ;; esac
  count_missing "$(sed -nE 's/^ *Name: (.*)/\1/p' <<<"$dump")"
  imports="$(grep -iE '^ *Name: (vcruntime|msvcp|ucrtbase|api-ms-win-crt-)' <<<"$dump" || true)"
  [ -z "$imports" ] || {
    note "$out/histq_spike.dll imports a C runtime: $imports"
    CRT_IMPORTS=$((CRT_IMPORTS + $(wc -l <<<"$imports")))
  }
}

# --- the Windows VM --------------------------------------------------------------------------------------------------

if command -v vmpal >/dev/null; then
  VMPAL=(vmpal)
else
  VMPAL=('/Applications/VMPal.app/Contents/Helpers/VMPalMachine.app/Contents/MacOS/VMPalMachine' --cli)
fi
GUEST="C:\\HistqQA\\spike-gate-$STAMP"
ZIP="histq-spike-gate-$STAMP.zip"

# No double quotes in the command: it goes through two command lines.
guest_powershell() {
  "${VMPAL[@]}" exec "$WINVM" --timeout 10m -- powershell.exe -NoProfile -NonInteractive -Command "$1" >&2
}
# shellcheck disable=SC2329
remove_from_guest() {
  guest_powershell "Remove-Item -Recurse -Force -ErrorAction SilentlyContinue -LiteralPath '$GUEST'; \
Remove-Item -Force -ErrorAction SilentlyContinue -LiteralPath (Join-Path \$env:USERPROFILE 'Downloads\\$ZIP'); \
if (Test-Path -LiteralPath '$GUEST') { exit 1 }; exit 0"
}

# Dies unless the VM runs, takes commands and nobody uses it.
check_vm() {
  local status
  status="$("${VMPAL[@]}" status "$WINVM" --json)" || die "the VM $WINVM is stopped or cannot be reached: $status"
  # vm_has <what must be true>
  vm_has() { jq -e "$1" >/dev/null 2>&1 <<<"$status"; }
  vm_has '.state == "running" and .available == true and .vm.tools.connected == true and .executionAvailable == true' ||
    die "the VM $WINVM is not running or cannot run commands"
  vm_has '.enabled == true and .authorized == true' || die "the VM $WINVM does not allow agent control"
  vm_has '.controller == "free" and .mask.state == "off"' || die "the VM $WINVM is busy"
}

# check_guest_path <path> <zip>
check_guest_path() {
  case "$1" in *\'* | *\"*) die "no quotes in a path: $1" ;; esac
  guest_powershell "if (-not (Test-Path -LiteralPath '$1')) { exit 1 }; exit 0" ||
    die "not in the VM: $1 (unpack $2 of C:\\HistqQA\\data there, or name another path)"
}

run_windows() {
  local arch
  for arch in arm64 x64; do
    [ -f "$OUT/windows-$arch/histq_spike.dll" ] || die "there is no DLL for $arch: see S1"
  done
  rm -rf "$OUT/publish"
  for arch in arm64 x64; do
    note "publishing the C# harness for win-$arch"
    "$DOTNET" publish core/spike/dotnet/CoreSpike.csproj -c Release -r "win-$arch" --self-contained \
      -o "$OUT/publish/win-$arch" >&2 || die "the C# harness does not build"
    cp "$OUT/windows-$arch/histq_spike.dll" "$OUT/publish/win-$arch/"
  done
  ditto -c -k --norsrc --noextattr "$OUT/publish" "$TMP/$ZIP"

  # The builds took a while.
  check_vm
  if wants S4 S10; then check_guest_path "$WIN_REPO\\.git" fx-big-1m.zip; fi
  if wants S8; then check_guest_path "$WIN_FILE" fx-big-file.zip; fi
  note "copying $ZIP into the VM, unpacking it into $GUEST"
  GUEST_DIRTY=1
  "${VMPAL[@]}" cp "$TMP/$ZIP" "$WINVM:Downloads" >&2 || die "cannot copy into the VM"
  guest_powershell "New-Item -ItemType Directory -Force -Path '$GUEST' | Out-Null; \
tar.exe -xf (Join-Path \$env:USERPROFILE 'Downloads\\$ZIP') -C '$GUEST'; exit \$LASTEXITCODE" ||
    die "cannot unpack in the VM"

  for arch in arm64 x64; do
    judged run "$RESULTS" --label "win-$arch" --platform windows --hash "$HISTQ_CORE_HASH" --repo "cg=$WIN_REPO" \
      --file "$WIN_FILE" --experiments "$1" -- "${VMPAL[@]}" exec "$WINVM" --cwd "$GUEST" --timeout @LIMIT@ -- \
      "$GUEST\\win-$arch\\CoreSpike.exe"
  done
}

# --- the Mac ---------------------------------------------------------------------------------------------------------

PERF="$ROOT/build/qa/perf"
SMALL="$ROOT/build/qa/spike-50k"
BIG_FILE="$PERF/ux/fx/big-file/Sources/Big.swift"

# run_mac <label> <experiments> [--info] -- <harness command...>
run_mac() {
  local label="$1" experiments="$2"
  shift 2
  judged run "$RESULTS" --label "$label" --platform mac --hash "$HISTQ_CORE_HASH" --repo "cg=$PERF/big-cg" \
    --repo "no-cg=$PERF/big" --repo "50k=$SMALL/big" --file "$BIG_FILE" --experiments "$experiments" "$@"
}

# A harness with an older library fails by its core_hash.
build_swift_harness() {
  swift build -c release --package-path core/spike/swift --product CoreSpike >&2 || return 1
  SWIFT_HARNESS="$(swift build -c release --package-path core/spike/swift --show-bin-path)/CoreSpike"
}

run_mac_harnesses() {
  local also="" experiment gate
  [ -f "$OUT/apple/libhistq_spike.a" ] || die "there is no library for this Mac: see S1"
  if wants S2 S3 S4 S9 S10; then [ -d "$PERF/big-cg/.git" ] || die "no repo $PERF/big-cg"; fi
  if wants S2 S3; then [ -d "$PERF/big/.git" ] || die "no repo $PERF/big"; fi
  if wants S8; then [ -f "$BIG_FILE" ] || die "no $BIG_FILE"; fi
  if wants S2 && [ ! -d "$SMALL/big/.git" ]; then
    note "making the 50,000-commit repo in $SMALL"
    scripts/make-fixtures.sh "$SMALL" --big 50000 >&2 || die "cannot make the 50,000-commit repo"
  fi

  if [ -n "$FAKE" ]; then
    run_mac fake "$1" -- "$FAKE"
    return
  fi
  build_swift_harness || die "the Swift harness does not build"
  run_mac swift "$1" -- "$SWIFT_HARNESS"

  # The C# harness on this Mac is extra information.
  for experiment in S4 S5 S7 S8 S10 S11; do
    if wants $experiment; then also="$also $experiment"; fi
  done
  if [ -z "$also" ] || [ ! -f core/spike/dotnet/CoreSpike.csproj ]; then return; fi
  "$DOTNET" build core/spike/dotnet/CoreSpike.csproj -c Release >&2 || {
    note "the C# harness does not build on this Mac: no INFO lines"
    return
  }
  cp "$OUT/host/libhistq_spike.dylib" core/spike/dotnet/bin/Release/net10.0/
  gate=$FAILED
  run_mac csharp-mac "$also" --info -- "$DOTNET" core/spike/dotnet/bin/Release/net10.0/CoreSpike.dll
  FAILED=$gate
}

# --- main ------------------------------------------------------------------------------------------------------------

if [ "$MODE" = windows ]; then
  [ -n "${WINVM:-}" ] || die "set WINVM to the VMPal id of the Windows VM"
  check_vm
fi
[ -z "$FAKE" ] || echo "FAKE HARNESS $FAKE: a test of run-gate.sh, NOT a gate result"

export MACOSX_DEPLOYMENT_TARGET
build_mac
build_windows arm64 aarch64-pc-windows-msvc
build_windows x64 x86_64-pc-windows-msvc
# SwiftPM takes the deployment target from the package.
unset MACOSX_DEPLOYMENT_TARGET
judged s1 "$RESULTS" "$(printf \
  '{"outputs_linked":%d,"machine_arm64":"%s","machine_x64":"%s","vc_runtime_imports":%d,"missing_exports":%d}' \
  $LINKED "$MACHINE_ARM64" "$MACHINE_X64" $CRT_IMPORTS $MISSING_EXPORTS)"

REST=""
for experiment in $WANTED; do [ "$experiment" = S1 ] || REST="$REST $experiment"; done
case "$MODE:$REST" in
  mac:?*) run_mac_harnesses "$REST" ;;
  windows:?*) run_windows "$REST" ;;
esac
note "results: $RESULTS"

if [ -n "$FAKE" ]; then
  echo "FAKE HARNESS: NOT a gate result"
  [ $FAILED -ne 0 ] || exit 3
fi
exit $FAILED
