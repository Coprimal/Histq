#!/usr/bin/env python3
"""UX latency stats: cuts a Histq timing.log (DEBUG or HISTQ_PERF build) into one window per click and prints, per
window, the first feedback, the content / settled times and the git processes it ran.

Usage:
  perf-ux-stats.py --row <scenario> <timing.log>     one summary row for one run (scripts/perf-ux.sh prints it)
  perf-ux-stats.py <scenario> <timing.log>…          the scenario's table over the given runs
  perf-ux-stats.py <results/<label> dir>             the table of every scenario in a results label folder

Each `<x>.timing.log` may have a `<x>.refresh.log` beside it (a state dir's `refresh.log` too) and a `<x>.meta` (the
harness's notes: the outside edit's time, repo and file). Times are ms since launch; a `git` line is written when its
process ends, so it started at `t - ms`. Git lines whose verb starts with `-` or whose repo is `/` are the startup
probes and are dropped.

Click windows: `select commit|wip|file|tab|pr …` (reads; after `walk start` when the run walks) and `op-click` (writes).
A window runs to the next click. Feedback and content lines are matched to their click by detail (`select file X` ->
`placeholder file X`, `content file X`), up to the next click of the same detail, so a late line is never given to
the wrong click. A tab click's content is `content commits <repo>` of the repo its `tab-shown` names (logged when a
layout becomes shown, on revisits too; none in the window: no content). Writes: pre = op-start - op-click, end =
op-end - op-click, settled = op-settled - op-click, O1 = end - the main git command (the longest line of the scenario's
main verb inside op-start..op-end), O2 = op-settled - op-end, O3 = first graph-reload after op-end - op-end,
unaccounted = op-end - op-start - the serial git ms inside it.
Serial ms is the union of the processes' intervals (what a strictly one-after-the-other run would add up to).

The extra scenarios (perf-ux.sh's EXTRA_SCENARIOS) add the line their later gate reads (`gates`): `tool-load`
first / done / n, `menu-built`, `shift-range` (its first number), `restore-scroll` + `misses`, `find-index`,
`scroll-page`, `editor-colour` / `editor-key`, `conflict-load` / `conflict-tick`, `row-draw`. Pull request opens
(`pr-open*`) add, per open, `content pr <n> first` from the click, the `http` lines and their count per route, and the
serial depth: the longest chain of `http` intervals one after the other (each starting at or after the previous one's
end) among those that started after the click and ended before `first`. The thread actions (`pr-reply`, `pr-resolve`,
`pr-react`) add the `http` lines that started at or after the action's answer, up to its `settled` line.

Main-thread stalls: the watchdog's `main-stall <ms>` line is written when the stall ends (and under-reads it by 0-16 ms),
so a stall began at `t - ms`; each is listed as `start=<t - ms> ms=<ms> after=<the last other line at or before its
start>`. Neither `main-stall` nor the UI walk's `ui-step` lines count as activity (`settled`). Per run: `stall-max`
(0 without a stall), `n>=100`, `n>=250`, `gate-cand` (stalls >= 234 ms: a 250 ms stall may read as low as 234),
`launch-stall-max`, the largest stall that began in the launch window, `later-stall-max`, the largest that began at or
after its end, and `driven-stall-max`, the largest that began inside the span the harness drove: the first `ui-step` to
`walk done` (a `-HistqUIWalk` run), else the first `walk start` to `walk done` (`-HistqMenuWalk` and the other walks),
else the first `select palette` or `select file search` to the run's end (palette-refs, file-search-50k), else the first
`refresh` line with a `refs` scope (refresh.log: the app's own mark, on the main thread, of the refresh it starts) at or
after the first `refs-edit` anchor in the meta to the run's end (refs-refresh: the anchor is the last log line before
the move, so it can precede a post-load stall still running; that stall is not the refresh's); `-` without any of those
(refs-refresh without such a refresh line too). The go/skip verdict and the
keep/revert rule read `driven-stall-max` when it is there, else `later-stall-max` (which also holds a post-load stall
that no driven step caused).
The launch window ends at the earliest of the first `walk start`, the first `op-click`, the harness's first outside edit
(`edit` / `refs-edit` in the meta), the first `content log-complete` (the launch's own log read) and the first driven
palette or file-search line (`select palette`, `palette frame open`, `select file search`, `placeholder file search`:
palette-refs and file-search-50k have no `walk start`); with none of those, at the run's end. Other `select` lines do not
end it: a `-HistqSelect` launch seam logs one within the first second, which would make the same first-load stall launch
in one scenario and not in another. Only 100-250 ms stalls depend on the window: one >= 250 ms fails wherever it falls.
A click window's `stall-max` is the largest stall that began inside it. Gate: a run FAILs when any stall is >= 250 ms
(launch included) or any stall outside the launch window is >= 100 ms; the scenario's `stall-gate` is PASS when its best
run passes (minimum over runs, as the plan's keep/revert rule judges), and its line counts the runs that failed, so an
outlier stays visible. A run the harness judged invalid (its meta's `exercised` verdict starts with `NOT EXERCISED`, or
its `end` result is not `ok*`) is listed as `run <name>: NOT EXERCISED` and counted as failed, but left out of the gate,
the stall columns over runs and the windows' `stall-max`; a meta without an `exercised` line (older results) is never invalid.
"""
import bisect
import os
import re
import statistics
import sys
from collections import Counter, defaultdict

# Scenario -> groups of verbs; the main command is the longest line of each group present, summed (pull: its fetch
# plus its merge or rebase).
MAIN_VERBS = {
    "checkout": [{"checkout", "switch"}],
    "commit": [{"commit"}],
    "outside-edit": [{"commit"}],
    "stash": [{"stash"}],
    "rebase": [{"rebase"}],
    "fetch": [{"fetch"}],
    "pull": [{"fetch", "pull"}, {"merge", "rebase"}],
    "push": [{"push"}],
}

READS = {"sel-adjacent", "sel-repeat", "sel-far", "sel-wip", "file-commit", "file-wip", "tabs", "files-50k", "diff-2mb",
         "diff-2mb-full", "long-line"}
PR_ACTIONS = {"pr-reply", "pr-resolve", "pr-react"}
PRS = {"pr-open", "pr-open-slow", "pr-action", "pr-mergeable", "pr-open-pages", "pr-open-pages-gitlab",
       "pr-open-gitlab", "pr-open-bitbucket", "pr-open-bbdc", "pr-open-azure"} | PR_ACTIONS
CLICK_KINDS = ("commit ", "wip", "file ", "tab ", "pr ")
FEEDBACK = ("placeholder", "content-info", "content", "tab-shown", "op-feedback")
REREAD_VERBS = {"status", "for-each-ref", "log", "rev-list"}
# Main-thread stall gate (see the docstring).
STALL_FAIL_MS = 250
STALL_LATER_MS = 100
STALL_CANDIDATE_MS = 234
# Lines that are not the app's activity: never the end of a window's `settled`.
NOT_ACTIVITY = ("walk", "tab-frame", "mem", "select", "refresh", "main-stall", "ui-step")


def main_verbs(scenario):
    for prefix, groups in MAIN_VERBS.items():
        if scenario == prefix or scenario.startswith(prefix + "-"):
            return groups
    return []


# ---- Parsing ----


class Git:
    __slots__ = ("end", "start", "ms", "verb", "repo", "exit", "signal")

    def __init__(self, t, detail):
        tokens = detail.split(" ")
        self.exit = self.signal = None
        while len(tokens) > 3 and re.match(r"^(exit|signal)=", tokens[-1]):
            key, value = tokens.pop().split("=", 1)
            setattr(self, key, value)
        self.verb = tokens[0]
        self.ms = float(tokens[1])
        self.repo = " ".join(tokens[2:])
        self.end = t
        self.start = t - self.ms


def sibling(timing, suffix):
    """`x.timing.log` -> `x.<suffix>`; a state dir's `timing.log` -> `refresh.log` beside it."""
    if timing.endswith(".timing.log"):
        return timing[: -len("timing.log")] + suffix
    return os.path.join(os.path.dirname(timing), suffix)


def read_lines(path):
    out = []
    try:
        with open(path, errors="replace") as handle:
            for raw in handle:
                parts = raw.rstrip("\n").split(" ", 2)
                if len(parts) < 2:
                    continue
                try:
                    t = float(parts[0])
                except ValueError:
                    continue
                out.append((t, parts[1], parts[2] if len(parts) > 2 else ""))
    except FileNotFoundError:
        pass
    return out


def read_meta(path):
    meta = {}
    try:
        with open(path) as handle:
            for raw in handle:
                key, _, value = raw.rstrip("\n").partition(" ")
                meta[key] = value
    except FileNotFoundError:
        pass
    return meta


class Run:
    def __init__(self, timing):
        self.path = timing
        lines = read_lines(timing)
        refresh = [(t, "refresh", d) for t, e, d in read_lines(sibling(timing, "refresh.log")) if e == "refresh"]
        self.events = sorted(lines + refresh, key=lambda line: line[0])
        self.meta = read_meta(sibling(timing, "meta"))
        self.gits = []
        for t, event, detail in self.events:
            if event != "git":
                continue
            try:
                git = Git(t, detail)
            except (ValueError, IndexError):
                continue
            if git.verb.startswith("-") or git.repo == "/":
                continue
            self.gits.append(git)
        self.end = self.events[-1][0] if self.events else 0.0
        self.stalls = None
        self.file_lines = {}
        for _, event, detail in self.events:
            match = event == "file-load" and re.search(r" lines=(\d+)", detail)
            if match:
                self.file_lines.setdefault(detail.split(" env=")[0], int(match.group(1)))

    def first(self, start, stop, test):
        for t, event, detail in self.events:
            if t < start:
                continue
            if t > stop:
                return None
            if test(event, detail):
                return t
        return None

    def gits_in(self, start, stop, repo=None):
        return [g for g in self.gits if start <= g.start < stop and (repo is None or g.repo == repo)]


def serial_ms(gits):
    total, cur_start, cur_end = 0.0, None, None
    for g in sorted(gits, key=lambda g: g.start):
        if cur_end is None or g.start > cur_end:
            if cur_end is not None:
                total += cur_end - cur_start
            cur_start, cur_end = g.start, g.end
        else:
            cur_end = max(cur_end, g.end)
    if cur_end is not None:
        total += cur_end - cur_start
    return total


def git_summary(gits):
    verbs = Counter()
    counts = Counter()
    for g in gits:
        verbs[g.verb] += g.ms
        counts[g.verb] += 1
    top = " ".join(f"{v}*{counts[v]}:{ms:.0f}" for v, ms in verbs.most_common(3))
    return {
        "verb-ms": verbs,
        "verb-n": counts,
        "git": len(gits),
        "git-ms": sum(g.ms for g in gits),
        "serial": serial_ms(gits),
        "signal": sum(1 for g in gits if g.signal),
        "top": top or "-",
    }


# ---- Windows ----


def clicks(run, scenario):
    """(t, kind, detail) of each click: reads after `walk start` (when there is one), writes on op-click."""
    walk = run.first(0, float("inf"), lambda e, d: e == "walk" and d.startswith("start"))
    # The checks tabs-ignored and tabs-tracked are `tabs` walks.
    is_read, is_pr = scenario in READS or scenario.startswith("tabs-"), scenario in PRS
    is_write = not is_read and not is_pr and scenario != "-"
    out = []
    for t, event, detail in run.events:
        if event == "op-click" and not is_read and not is_pr:
            out.append((t, "op", detail))
        elif event == "select" and detail.startswith(CLICK_KINDS) and not is_write:
            if (is_pr and not detail.startswith("pr ")) or (walk is not None and t < walk):
                continue
            out.append((t, "select", detail))
    return out


def edit_anchor(run):
    parts = run.meta.get("edit", "").split(" ", 2)
    if len(parts) < 3:
        return None
    try:
        return float(parts[0]), parts[1], parts[2]
    except ValueError:
        return None


def windows(run, scenario):
    cs = clicks(run, scenario)
    anchor = edit_anchor(run)
    seen = set()
    out = []
    tail = run.first(0, float("inf"), lambda e, d: e == "walk" and d == "tail")
    for i, (t, kind, detail) in enumerate(cs):
        stop = cs[i + 1][0] if i + 1 < len(cs) else run.end + 1
        if kind == "op" and anchor and t < anchor[0] < stop:
            stop = anchor[0]
        if kind == "op":
            w = op_window(run, scenario, t, detail, stop)
        else:
            same = next((c[0] for c in cs[i + 1 :] if c[2] == detail), t + 10000)
            w = read_window(run, t, detail, stop, same)
            key = detail
            w["group"] = "revisit" if key in seen else "first"
            seen.add(key)
            if detail.startswith("tab ") and tail is not None and t > tail:
                w["group"] = "tail-changed" if anchor and anchor[1] == w.get("repo") else "tail-same"
            if detail.startswith("file "):
                lines = run.file_lines.get(detail[5:])
                w["lines"] = lines
                w["group"] += " " + bucket(lines)
            if detail.startswith("wip") or (scenario == "sel-wip" and detail.startswith("commit ")):
                w["group"] = ("wip " if detail.startswith("wip") else "commit ") + w["group"]
        w["t"] = t
        w["detail"] = detail
        out.append(w)
    return out


def bucket(lines):
    if lines is None:
        return "lines=?"
    if lines <= 200:
        return "<=200 lines"
    if lines <= 1400:
        return "<=1400 lines"
    return ">1400 lines"


def read_window(run, t, detail, stop, same):
    """A read click: `detail` is `commit <sha>`, `wip`, `file <path>`, `tab <i>` or `pr <n>`."""
    w = {"kind": "read"}
    is_tab = detail.startswith("tab ")
    if is_tab:
        index = detail[4:]
        shown = None
        for tt, event, d in run.events:
            if tt >= t and tt < stop and event == "tab-shown" and d.split(" ")[0] == index:
                shown = (tt, d.split(" ", 1)[1] if " " in d else "")
                break
        w["repo"] = shown[1] if shown else None
        w["F"] = shown[0] - t if shown else None
        commits = None
        if shown:
            commits = run.first(t, stop, lambda e, d: e == "content" and d == "commits " + shown[1])
        w["content"] = commits - t if commits is not None else None
        frame = None
        for tt, event, d in run.events:
            if t <= tt < stop and event == "tab-frame" and d.split(" ")[0] == index:
                frame = d
                break
        if frame:
            m = re.search(r"max=([\d.]+) over16=([\d.]+)", frame)
            if m:
                w["frame-max"], w["over16"] = float(m.group(1)), float(m.group(2))
        gits = run.gits_in(t, stop)
        by_repo = defaultdict(Counter)
        for g in gits:
            by_repo[g.repo][g.verb] += 1
        w["repo-verbs"] = by_repo
        w["repos"] = " ".join(
            f"{repo}[{','.join(f'{v}*{n}' for v, n in verbs.most_common())}]" for repo, verbs in sorted(by_repo.items())
        ) or "-"
        if w["repo"]:
            w["reread"] = sum(1 for g in gits if g.repo == w["repo"] and g.verb in REREAD_VERBS)
    else:
        bound = min(same, t + 10000)

        def matches(event, d):
            return event in FEEDBACK and (d == detail or d.startswith(detail + " "))

        first = run.first(t, bound, matches)
        w["F"] = first - t if first is not None else None
        content = run.first(t, bound, lambda e, d: e == "content" and d == detail)
        w["content"] = content - t if content is not None else None
        spin = run.first(t, bound, lambda e, d: e == "spinner" and d == detail)
        w["spinner"] = spin - t if spin is not None else None
    last = None
    for tt, event, _ in run.events:
        if tt >= stop:
            break
        if tt > t and event not in NOT_ACTIVITY:
            last = tt
    w["settled"] = last - t if last is not None else None
    w["stall-max"] = window_stall_max(run, t, stop)
    w.update(git_summary(run.gits_in(t, stop)))
    return w


def op_window(run, scenario, t, detail, stop):
    op_id, _, rest = detail.partition(" ")
    w = {"kind": "op", "op": rest.split(" ")[0] if rest else "?"}

    def line(event, test=lambda d: True):
        return run.first(t, float("inf"), lambda e, d: e == event and d.split(" ")[0] == op_id and test(d))

    start = line("op-start")
    end = line("op-end")
    settled = line("op-settled")
    end_detail = next((d for tt, e, d in run.events if e == "op-end" and d.split(" ")[0] == op_id), "")
    w["result"] = end_detail.split(" ")[1] if " " in end_detail else "?"
    w["pre"] = start - t if start is not None else None
    w["end"] = end - t if end is not None else None
    w["settled"] = settled - t if settled is not None else None
    feedback = run.first(t, stop, lambda e, d: e == "op-feedback")
    w["F"] = feedback - t if feedback is not None else None
    w["feedback"] = next((d for tt, e, d in run.events if tt == feedback and e == "op-feedback"), "-")
    w["O2"] = settled - end if settled is not None and end is not None else None
    if end is not None:
        reload = run.first(end, stop, lambda e, d: e == "graph-reload")
        w["O3"] = reload - end if reload is not None else None
    else:
        w["O3"] = None
    main_ms, main_names = 0.0, []
    if start is not None and end is not None:
        lane = [g for g in run.gits if g.start >= start - 0.5 and g.end <= end + 0.5]
        for group in main_verbs(scenario):
            best = max((g for g in lane if g.verb in group), key=lambda g: g.ms, default=None)
            if best:
                main_ms += best.ms
                main_names.append(f"{best.verb}:{best.ms:.0f}")
        w["main"] = " + ".join(main_names) or "none"
        w["O1"] = (end - t) - main_ms if main_names else None
        lane_serial = serial_ms(lane)
        w["lane-git"] = len(lane)
        w["unaccounted"] = (end - start) - lane_serial
    else:
        w["main"] = "none"
        w["O1"] = w["unaccounted"] = None
    w["stall-max"] = window_stall_max(run, t, stop)
    w.update(git_summary(run.gits_in(t, stop)))
    return w


# ---- Main-thread stalls ----


class Stall:
    __slots__ = ("start", "ms", "after")

    def __init__(self, start, ms, after):
        self.start, self.ms, self.after = start, ms, after


def stalls(run):
    """Each `main-stall <ms>` line as a Stall: began at `t - ms`, after the last other line at or before that."""
    if run.stalls is None:
        others = [line for line in run.events if line[1] != "main-stall"]
        times = [line[0] for line in others]
        run.stalls = []
        for t, event, detail in run.events:
            ms = number(detail.split(" ")) if event == "main-stall" else None
            if ms is None:
                continue
            i = bisect.bisect_right(times, t - ms)
            after = f"{others[i - 1][1]} {others[i - 1][2]}".strip()[:60] if i else "-"
            run.stalls.append(Stall(t - ms, ms, after))
    return run.stalls


# The first line of a driven palette or file search (palette-refs, file-search-50k: no `walk start`).
DRIVEN_MARKS = (("select", "palette"), ("palette", "frame open"), ("select", "file search"),
                ("placeholder", "file search"))


def launch_end(run):
    """The end of the launch window (see the docstring)."""
    marks = [run.first(0, float("inf"), lambda e, d: e == "walk" and d.startswith("start")),
             run.first(0, float("inf"), lambda e, d: e == "op-click"),
             run.first(0, float("inf"), lambda e, d: e == "content" and d.startswith("log-complete")),
             run.first(0, float("inf"), lambda e, d: any(e == me and d.startswith(md) for me, md in DRIVEN_MARKS))]
    for raw in read_lines_raw(sibling(run.path, "meta")).splitlines():
        key, _, rest = raw.partition(" ")
        if key in ("edit", "refs-edit"):
            marks.append(number(rest.split(" ")))
    marks = [m for m in marks if m is not None]
    return min(marks) if marks else run.end + 1


def window_stall_max(run, t, stop):
    return max((s.ms for s in stalls(run) if t <= s.start < stop), default=0.0)


def driven_span(run):
    """The span the harness drove (see the docstring): (start, end), None without a driver."""
    inf = float("inf")
    start = run.first(0, inf, lambda e, d: e == "ui-step")
    if start is None:
        start = run.first(0, inf, lambda e, d: e == "walk" and d.startswith("start"))
    if start is not None:
        done = run.first(start, inf, lambda e, d: e == "walk" and d == "done")
        return start, done if done is not None else run.end + 1
    start = run.first(0, inf, lambda e, d: e == "select" and d in ("palette", "file search"))
    if start is None:
        for raw in read_lines_raw(sibling(run.path, "meta")).splitlines():
            key, _, rest = raw.partition(" ")
            if key == "refs-edit":
                # The anchor lags the move and precedes any post-load stall still running: start at the app's own
                # mark of the refresh the moves caused instead (None: the moves were never read).
                anchor = number(rest.split(" "))
                if anchor is not None:
                    start = run.first(anchor, inf, lambda e, d: e == "refresh" and "refs" in d)
                break
    return None if start is None else (start, run.end + 1)


def stall_summary(run):
    """The run's stall columns, its launch window's end and its gate (True = pass)."""
    ss = stalls(run)
    end = launch_end(run)
    later = [s.ms for s in ss if s.start >= end]
    span = driven_span(run)
    return {
        "stall-max": max((s.ms for s in ss), default=0.0),
        "n>=100": sum(1 for s in ss if s.ms >= 100),
        "n>=250": sum(1 for s in ss if s.ms >= STALL_FAIL_MS),
        "gate-cand": sum(1 for s in ss if s.ms >= STALL_CANDIDATE_MS),
        "launch-stall-max": max((s.ms for s in ss if s.start < end), default=0.0),
        "later-stall-max": max(later, default=0.0),
        "driven-stall-max": max((s.ms for s in ss if span[0] <= s.start < span[1]), default=0.0) if span else None,
        "launch-end": end,
        "pass": all(ms < STALL_FAIL_MS for ms in (s.ms for s in ss)) and all(ms < STALL_LATER_MS for ms in later),
    }


STALL_COLUMNS = ("stall-max", "n>=100", "n>=250", "gate-cand", "launch-stall-max", "later-stall-max", "driven-stall-max")


def stall_text(summary, gate=True):
    return (" ".join(f"{key}={fmt(summary[key]) if 'max' in key else summary[key]}" for key in STALL_COLUMNS)
            + f" launch-end={fmt(summary['launch-end'])}"
            + (f" gate={'PASS' if summary['pass'] else 'FAIL'}" if gate else ""))


def not_exercised(run):
    """Why the harness judged the run invalid (its meta's `exercised` verdict starts with NOT EXERCISED, or its `end`
    result is not `ok*`), else None. A meta without an `exercised` line (older results) is never invalid."""
    verdict = run.meta.get("exercised")
    if verdict is None:
        return None
    if verdict.startswith("NOT EXERCISED"):
        return verdict
    result = run.meta.get("end", "").partition(" ")[2]
    return None if result.startswith("ok") else f"NOT EXERCISED (end {result or 'missing'})"


def stall_lines(run):
    return [f"stall start={fmt(s.start)} ms={fmt(s.ms)} after={s.after}" for s in stalls(run)]


# ---- Run-level extras ----


def proof(run, scenario):
    """The proof that an outside change was read (CONTRIBUTING.md, "UX latency benchmark"): after the harness's edit, a
    `refresh` (refresh.log), a `refresh-read` and a `git status` of that repo, then, once that status is in, the graph's
    reaction to the WIP row appearing: `log-again synthetic` or `graph-reload`. In `tabs` the hidden repo holds its
    refresh until it is shown (task 3.6): after its `select tab`, a `git status` of that repo, a `refresh-read`, then
    `log-start` or `log-again synthetic` and the log's `graph-reload` (the switch's own `graph-reload` comes before and
    does not count). In the file-wip tail the file was already changed, so the WIP row stays and no graph line is due;
    a `file-load` of the open file is due instead. pass(<a>/<b>ms) = from the edit / from the `refresh` line (in
    `tabs`, from the `select tab`) to the last of those lines; the first number is an upper bound (the edit's time is
    the last log line before it, which can be up to 1 s earlier after `op-settled`), the second is the watcher's own
    latency (in `tabs`, the select's)."""
    # The checks tabs-ignored and tabs-tracked are `tabs` walks.
    scenario = "tabs" if scenario.startswith("tabs-") else scenario
    anchor = edit_anchor(run)
    if anchor is None:
        return None
    t0, repo, path = anchor
    inf = float("inf")
    refresh = run.first(t0, inf, lambda e, d: e == "refresh")
    if refresh is None:
        return "fail(no refresh)"
    missing = []
    if scenario == "tabs":
        index = next((d.split(" ")[0] for _, e, d in run.events if e == "tab-shown" and d.split(" ", 1)[-1] == repo), None)
        refresh = run.first(t0, inf, lambda e, d: e == "select" and d == f"tab {index}")
        if refresh is None:
            return "fail(no select tab)"
    read = run.first(refresh, inf, lambda e, d: e == "refresh-read")
    if read is None:
        missing.append("refresh-read")
    status = min((g.end for g in run.gits if g.repo == repo and g.verb == "status" and g.end >= refresh), default=None)
    if status is None:
        missing.append("git status " + repo)
    found = [read, status]
    after = status if status is not None else refresh
    if scenario == "tabs":
        log = run.first(max(t for t in found + [refresh] if t is not None), inf,
                        lambda e, d: (e == "log-again" and d == "synthetic") or e == "log-start")
        graph = run.first(log, inf, lambda e, d: e == "graph-reload") if log is not None else None
        if graph is None:
            missing.append("log-start|log-again synthetic, then graph-reload")
        found.append(graph)
    elif scenario != "file-wip":
        graph = run.first(after, inf, lambda e, d: (e == "log-again" and d == "synthetic") or e == "graph-reload")
        if graph is None:
            missing.append("log-again synthetic|graph-reload")
        found.append(graph)
    else:
        load = run.first(refresh, inf, lambda e, d: e == "file-load" and d.startswith(path + " "))
        if load is None:
            missing.append("file-load " + path)
        found.append(load)
    if missing:
        return "fail(no " + ", ".join(missing) + ")"
    last = max(t for t in found if t is not None)
    return f"pass({last - t0:.0f}/{last - refresh:.0f}ms)"


def is_tabs(scenario):
    return scenario == "tabs" or scenario.startswith("tabs-")


def focus_check(run, scenario):
    """`tabs*`: each `select tab <i>` is followed, before the next click, by `tab-shown <i> <repo>` and exactly one
    `focus <repo> <kind>` naming that repo (`WindowModel.focusShownTab`). fail(<detail>) names the first bad switch."""
    if not is_tabs(scenario):
        return None
    cs = clicks(run, scenario)
    for i, (t, _, detail) in enumerate(cs):
        if not detail.startswith("tab "):
            continue
        index = detail[4:]
        stop = cs[i + 1][0] if i + 1 < len(cs) else run.end + 1
        inside = [(e, d) for tt, e, d in run.events if t <= tt < stop]
        shown = next(
            (d.split(" ", 1)[1] for e, d in inside if e == "tab-shown" and d.split(" ")[0] == index and " " in d), None
        )
        where = f"{detail} at {t:.0f}"
        if shown is None:
            return f"fail({where}: no tab-shown)"
        focus = [d.rsplit(" ", 1)[0] for e, d in inside if e == "focus"]
        if not focus:
            return f"fail({where}: no focus line)"
        wrong = next((repo for repo in focus if repo != shown), None)
        if wrong is not None:
            return f"fail({where}: focus {wrong}, shown {shown})"
        if len(focus) > 1:
            return f"fail({where}: {len(focus)} focus lines)"
    return "pass" if cs else "fail(no select tab)"


def pr_extras(run):
    out = {}
    for t, event, detail in run.events:
        m = event == "content" and re.match(r"^pr (\d+) action (\S+) (ok|failed)$", detail)
        if m:
            reload = run.first(t, float("inf"), lambda e, d: e == "content" and d == f"pr {m.group(1)} reloaded")
            out["action"] = f"{m.group(2)} {m.group(3)}"
            out["action->reloaded"] = reload - t if reload is not None else None
            break
    mergeable = [t for t, e, d in run.events if e == "content" and re.match(r"^pr \d+ mergeable ", d)]
    if mergeable:
        out["mergeable"] = len(mergeable)
        out["mergeable-gaps"] = [b - a for a, b in zip(mergeable, mergeable[1:])]
    return out


# ---- Extra scenarios: gate lines ----

# Gate labels that are counts per run, printed as one number.
COUNTS = {"tool-load lines", "log signal", "index-desync"}


def lines_of(run, event, kind=None):
    """The detail words of each `event` line, without its first word, which must be `kind` when given."""
    out = []
    for _, e, d in run.events:
        words = d.split(" ")
        if e == event and (kind is None or words[0] == kind):
            out.append(words if kind is None else words[1:])
    return out


def number(words, index=0):
    try:
        return float(words[index])
    except (IndexError, ValueError):
        return None


def field(words, key):
    """The number of a `key=<n>` word."""
    for word in words:
        if word.startswith(key + "="):
            try:
                return float(word[len(key) + 1 :])
            except ValueError:
                return None
    return None


def gates(run, scenario):
    """(label, values) of the line a later phase gates on, for the extra scenarios; `index-desync` when any."""
    out = []

    def add(label, values):
        out.append((label, [v for v in values if v is not None]))

    if scenario.startswith("history-") or scenario == "blame-deep":
        loads = lines_of(run, "tool-load", "blame" if scenario == "blame-deep" else "history")
        add("first", [field(w, "first") for w in loads])
        add("done", [field(w, "done") for w in loads])
        add("n", [field(w, "n") for w in loads])
        if scenario == "history-close":
            add("tool-load lines", [len(loads)])
            add("log signal", [sum(1 for g in run.gits if g.verb == "log" and g.signal)])
    elif scenario.startswith("menu-"):
        # menu-badge-refs: the badge menus on the many-refs fixture.
        kind = "badge" if scenario.startswith("menu-badge") else scenario[5:]
        add("menu-built", [number(w) for w in lines_of(run, "menu-built", kind)])
    elif scenario == "shift-click":
        add("shift-range", [number(w) for w in lines_of(run, "shift-range")])
    elif scenario == "hide-ref":
        lines = lines_of(run, "restore-scroll")
        add("restore-scroll", [number(w) for w in lines])
        add("misses", [field(w, "misses") for w in lines])
    elif scenario == "find-open":
        add("find-index", [number(w) for w in lines_of(run, "find-index")])
        add("find-index-build", [number(w, 1) for w in lines_of(run, "find-index-build")])
    elif scenario == "scroll-big":
        lines = lines_of(run, "scroll-page")
        add("scroll-page", [number(w) for w in lines])
        add("rows", [field(w, "rows") for w in lines])
    elif scenario == "editor-2mb":
        keys = [number(w) for w in lines_of(run, "editor-colour", "key")]
        add("colour-load", [number(w) for w in lines_of(run, "editor-colour", "load")])
        add("colour-key", keys)
        add("colour-last-key", keys[-1:])
        add("editor-key", [number(w) for w in lines_of(run, "editor-key")])
    elif scenario == "conflict-big":
        add("conflict-load", [number(w) for w in lines_of(run, "conflict-load")])
        add("conflict-tick", [number(w) for w in lines_of(run, "conflict-tick")])
    elif scenario.startswith("long-line"):
        kind = "blame" if scenario == "long-line-blame" else "diff"
        add("row-draw " + kind, [number(w) for w in lines_of(run, "row-draw", kind)])
    desync = len(lines_of(run, "index-desync"))
    if desync:
        add("index-desync", [desync])
    return out


def gate_text(label, values):
    if label in COUNTS:
        return f"{label}={int(values[0]) if values else '-'}"
    return f"{label}={short(values)}" + (f"(n={len(values)})" if len(values) > 1 else "")


# ---- Pull requests: http lines ----


def http_lines(run):
    """`http <METHOD> <route> <start-ms> <end-ms> <status>` lines as dicts."""
    out = []
    for _, event, detail in run.events:
        words = detail.split(" ")
        if event != "http" or len(words) < 5:
            continue
        start, end = number(words, -3), number(words, -2)
        if start is None or end is None:
            continue
        out.append({"key": words[0] + " " + " ".join(words[1:-3]), "start": start, "end": end, "status": words[-1]})
    return out


def serial_depth(requests):
    """The longest chain of requests one after the other (each starting at or after the previous one's end)."""
    ordered = sorted(requests, key=lambda r: r["end"])
    depth = []
    for i, r in enumerate(ordered):
        depth.append(1 + max((depth[j] for j in range(i) if ordered[j]["end"] <= r["start"]), default=0))
    return max(depth, default=0)


def routes(requests):
    counts = Counter(r["key"] for r in requests)
    return ",".join(f"{key}*{n}" for key, n in sorted(counts.items()))


FILE_WORDS = {"files", "diffs", "changes", "diff", "diffstat"}
FILE_SUFFIXES = (":x.diff", ":x.patch")  # Bitbucket Data Center's `pull-requests/<n>.diff`


def is_files(key):
    segments = key.split(" ", 1)[1].split("/")
    return bool(FILE_WORDS & set(segments)) or segments[-1] in FILE_SUFFIXES


def pr_opens(run):
    """Per `select pr <n>` click: `first` (ms from the click), the http lines from the click to the next select, the
    ones that ended before `first`, their serial depth and their routes, and `files-gap` (`content pr <n> files loaded`
    minus the end of the last files request before it)."""
    out = []
    selects = [(t, d) for t, e, d in run.events if e == "select"]
    for i, (t, detail) in enumerate(selects):
        m = re.match(r"^pr (\d+)$", detail)
        if not m:
            continue
        stop = selects[i + 1][0] if i + 1 < len(selects) else run.end + 1
        pr_number = m.group(1)
        first = run.first(t, stop, lambda e, d: e == "content" and d == f"pr {pr_number} first")
        window = [r for r in http_lines(run) if t <= r["start"] < stop]
        before = [r for r in window if first is not None and r["end"] <= first]
        loaded = run.first(t, stop, lambda e, d: e == "content" and d == f"pr {pr_number} files loaded")
        files = [r["end"] for r in window if loaded is not None and r["end"] <= loaded and is_files(r["key"])]
        out.append({
            "first": first - t if first is not None else None,
            "depth": serial_depth(before),
            "before": len(before),
            "http": len(window),
            "routes": routes(window),
            "files-gap": loaded - max(files) if files else None,
        })
    return out


def pr_action_http(run, scenario):
    """The thread action's answer (`content pr <n> action <kind> ok|failed`), its `settled` line (ms after the
    answer) and the http lines that started at or after the answer, up to `settled` (the run's end without one)."""
    kind = scenario[3:]
    for t, event, detail in run.events:
        m = event == "content" and re.match(rf"^pr (\d+) action {kind} (ok|failed)", detail)
        if not m:
            continue
        done = f"pr {m.group(1)} action {kind} settled"
        settled = run.first(t, float("inf"), lambda e, d: e == "content" and d == done)
        stop = settled if settled is not None else run.end
        after = [r for r in http_lines(run) if t <= r["start"] <= stop]
        return {"settled": settled - t if settled is not None else None, "http": len(after), "routes": routes(after)}
    return None


def walk_wall(run):
    start = run.first(0, float("inf"), lambda e, d: e == "walk" and d.startswith("start"))
    done = run.first(0, float("inf"), lambda e, d: e == "walk" and d == "done")
    return done - start if start is not None and done is not None else None


# ---- Formatting ----


def fmt(x):
    return "-" if x is None else f"{x:.0f}" if abs(x) >= 10 else f"{x:.1f}"


def stat(xs):
    xs = sorted(x for x in xs if x is not None)
    if not xs:
        return "n=0"
    p90 = xs[min(len(xs) - 1, int(len(xs) * 0.9))]
    return f"n={len(xs)} min={fmt(xs[0])} med={fmt(statistics.median(xs))} p90={fmt(p90)} max={fmt(xs[-1])}"


def short(xs):
    xs = sorted(x for x in xs if x is not None)
    if not xs:
        return "-"
    return f"{fmt(xs[0])}/{fmt(statistics.median(xs))}/{fmt(xs[-1])}"


def row(scenario, timing):
    """One line for one run (min/med/max over its windows for reads)."""
    run = Run(timing)
    ws = windows(run, scenario)
    parts = []
    ops = [w for w in ws if w["kind"] == "op"]
    reads = [w for w in ws if w["kind"] == "read"]
    for w in ops:
        parts.append(
            f"op {w['op']} {w['result']} F={fmt(w['F'])}({w['feedback'][:28]}) pre={fmt(w['pre'])} end={fmt(w['end'])}"
            f" settled={fmt(w['settled'])} O1={fmt(w['O1'])}[{w['main']}] O2={fmt(w['O2'])} O3={fmt(w['O3'])}"
            f" git={w['git']}/{fmt(w['git-ms'])}ms/serial {fmt(w['serial'])} sig={w['signal']}"
            f" unacc={fmt(w['unaccounted'])} top={w['top']}"
        )
    if reads:
        parts.append(
            f"clicks={len(reads)} F={short([w['F'] for w in reads])} content={short([w['content'] for w in reads])}"
            f" settled={short([w['settled'] for w in reads])} git/click={short([w['git'] for w in reads])}"
            f" serial/click={short([w['serial'] for w in reads])} sig={sum(w['signal'] for w in reads)}"
        )
        spins = [w.get("spinner") for w in reads if w.get("spinner") is not None]
        if spins:
            parts.append(f"spinner={short(spins)}")
        frames = [w.get("frame-max") for w in reads if w.get("frame-max") is not None]
        if frames:
            parts.append(f"frame-max={short(frames)}")
            rereads = [w["reread"] for w in reads if w.get("group") == "tail-same" and "reread" in w]
            parts.append(f"tail-same reread={rereads[0] if rereads else '-'}")
        if any("lines" in w for w in reads):
            big = [w["content"] for w in reads if (w.get("lines") or 0) > 1400]
            if big:
                parts.append(f"content>1400={short(big)}")
        wall = walk_wall(run)
        if wall is not None:
            parts.append(f"walk={fmt(wall)}ms")
    extras = pr_extras(run)
    if "action" in extras:
        parts.append(f"action {extras['action']} ->reloaded={fmt(extras['action->reloaded'])}")
    if "mergeable" in extras and scenario == "pr-mergeable":
        parts.append(f"mergeable lines={extras['mergeable']} gaps={'/'.join(fmt(g) for g in extras['mergeable-gaps'])}")
    p = proof(run, scenario)
    if p:
        parts.append(f"proof={p}")
    f = focus_check(run, scenario)
    if f:
        parts.append(f"focus={f}")
    gated = gates(run, scenario)
    if gated:
        parts.append(" ".join(gate_text(label, values) for label, values in gated))
    if scenario.startswith("pr-open"):
        for i, o in enumerate(pr_opens(run)):
            parts.append(
                f"{'open' if i == 0 else 'revisit'} first={fmt(o['first'])} depth={o['depth']}"
                f" http={o['before']}/{o['http']} files-gap={fmt(o['files-gap'])}"
                + (f" routes={o['routes'] or '-'}" if i == 0 else "")
            )
    if scenario in PR_ACTIONS:
        a = pr_action_http(run, scenario)
        parts.append(f"after-action http={a['http']} settled={fmt(a['settled'])} routes={a['routes'] or '-'}"
                     if a else "after-action: no answer line")
    if not ws and not gated:
        parts.append("no click window")
    parts.append(stall_text(stall_summary(run)))
    parts.extend(stall_lines(run))
    return " | ".join(parts)


METRICS_READ = ("F", "content", "spinner", "settled", "frame-max", "over16", "reread", "git", "git-ms", "serial", "signal",
                "stall-max")
METRICS_OP = ("F", "pre", "end", "settled", "O1", "O2", "O3", "git", "git-ms", "serial", "signal", "lane-git", "unaccounted",
              "stall-max")


def table(scenario, timings):
    """The scenario's table over its runs: min / median / p90 / max per metric and window group."""
    print(f"== {scenario}: {len(timings)} run(s)")
    groups = defaultdict(list)
    verbs = defaultdict(Counter)
    verb_n = defaultdict(Counter)
    repo_verbs = defaultdict(lambda: defaultdict(Counter))
    extras = defaultdict(list)
    gate_values = defaultdict(list)
    stall_runs = []
    for timing in timings:
        run = Run(timing)
        invalid = not_exercised(run)
        stall_runs.append((os.path.basename(timing), stall_summary(run), stall_lines(run), invalid))
        for w in windows(run, scenario):
            if invalid:
                w = dict(w, **{"stall-max": None})
            group = f"op {w['op']}" if w["kind"] == "op" else w.get("group", "?")
            groups[group].append(w)
            verbs[group].update(w["verb-ms"])
            verb_n[group].update(w["verb-n"])
            if w["kind"] == "op":
                extras["main " + group].append(w["main"])
                extras["result " + group].append(w["result"])
            for repo, counts in w.get("repo-verbs", {}).items():
                repo_verbs[group][repo].update(counts)
        p = proof(run, scenario)
        if p:
            extras["proof"].append(p)
        f = focus_check(run, scenario)
        if f:
            extras["focus"].append(f"focus={f}")
        wall = walk_wall(run)
        if wall is not None:
            extras["walk ms"].append(fmt(wall))
        pe = pr_extras(run)
        if "action" in pe:
            extras["action->reloaded ms"].append(fmt(pe["action->reloaded"]))
        if "mergeable" in pe and scenario == "pr-mergeable":
            extras["mergeable lines"].append(str(pe["mergeable"]))
        for label, values in gates(run, scenario):
            gate_values[label].extend(values)
        if scenario.startswith("pr-open"):
            opens = pr_opens(run)
            for key in ("first", "depth", "before", "http", "files-gap"):
                gate_values[f"open {key}"].append(opens[0][key] if opens else None)
            extras["open routes"].append(opens[0]["routes"] if opens else "-")
        if scenario in PR_ACTIONS:
            a = pr_action_http(run, scenario)
            gate_values["after-action http"].append(a["http"] if a else None)
            gate_values["after-action settled"].append(a["settled"] if a else None)
            extras["after-action routes"].append(a["routes"] if a else "-")
        uptime = read_lines_raw(sibling(timing, "uptime.txt"))
        if uptime:
            m = re.search(r"load averages?: ([\d.]+)", uptime)
            extras["load 1m"].append(m.group(1) if m else "?")
    for group, ws in sorted(groups.items()):
        print(f"  {group}: {len(ws)} window(s)")
        metrics = METRICS_OP if ws[0]["kind"] == "op" else METRICS_READ
        for key in metrics:
            values = [w.get(key) for w in ws]
            if any(v is not None for v in values):
                print(f"    {key:12s} {stat(values)}")
        n = max(len(ws), 1)
        top = " ".join(f"{v}*{verb_n[group][v] / n:.1f}:{ms / n:.0f}" for v, ms in verbs[group].most_common(6))
        print(f"    {'top verbs':12s} {top or '-'} (<verb>*<count>:<ms> per window)")
        for repo, counts in sorted(repo_verbs[group].items()):
            per = ",".join(f"{v}*{c / n:.1f}" for v, c in counts.most_common())
            print(f"    {'git ' + repo:12s} {per} (<verb>*<count> per window)")
    for key, values in gate_values.items():
        print(f"  {key:22s} {stat(values)}")
    for key, values in extras.items():
        print(f"  {key}: {' | '.join(values)}")
    valid = [summary for _, summary, _, invalid in stall_runs if invalid is None]
    for key in STALL_COLUMNS:
        print(f"  {key:22s} {stat([summary[key] for summary in valid])}")
    for name, summary, lines, invalid in stall_runs:
        if invalid:
            print(f"  run {name}: {invalid}, left out of the stall gate and columns | {stall_text(summary, gate=False)}")
        else:
            print(f"  run {name}: {stall_text(summary)}")
        for line in lines:
            print(f"    {line}")
    invalid = len(stall_runs) - len(valid)
    failed = sum(1 for summary in valid if not summary["pass"]) + invalid
    best = "PASS" if any(summary["pass"] for summary in valid) else "FAIL"
    print(f"  stall-gate {best} (best run {'passes' if best == 'PASS' else 'fails'}; {failed}/{len(stall_runs)} run(s)"
          f" failed{f' ({invalid} NOT EXERCISED)' if invalid else ''}: any stall >= {STALL_FAIL_MS} ms, or >="
          f" {STALL_LATER_MS} ms after the launch window)")


def read_lines_raw(path):
    try:
        with open(path) as handle:
            return handle.read()
    except FileNotFoundError:
        return ""


def label_dir(folder):
    by_scenario = defaultdict(list)
    for name in sorted(os.listdir(folder)):
        m = re.match(r"^(.+)-(\d+)\.timing\.log$", name)
        if m:
            by_scenario[m.group(1)].append((int(m.group(2)), os.path.join(folder, name)))
    head = read_lines_raw(os.path.join(folder, "HEAD")).strip()
    if head:
        print(f"HEAD: {head}")
    for scenario in sorted(by_scenario):
        table(scenario, [path for _, path in sorted(by_scenario[scenario])])


def main(argv):
    if len(argv) == 3 and argv[0] == "--row":
        print(row(argv[1], argv[2]))
    elif len(argv) == 1 and os.path.isdir(argv[0]):
        label_dir(argv[0])
    elif len(argv) >= 2:
        table(argv[0], argv[1:])
    else:
        print(__doc__.split("\n\n")[1], file=sys.stderr)
        return 2
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
