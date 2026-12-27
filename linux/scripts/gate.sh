#!/usr/bin/env bash
# Runs the UI gate of the Linux app in a Linux test VM, with the program of the last `buildvm.sh arm64 gate`.
#
#   gate.sh <test|test-x11> limits           print every criterion with its limit; touches no VM
#   gate.sh <test|test-x11> packages         say which runtime packages the VM lacks; installs nothing
#   gate.sh <test|test-x11> deploy <repo>    copy the program and a repo to the VM, old copies deleted first
#   gate.sh <test|test-x11> run <name>       every row, but for the clicks on the page
#   gate.sh <test|test-x11> show <seconds> <view> [<option>...]   open a view for a while and print what it finds
#   gate.sh <test|test-x11> remove           delete what deploy copied
#
# HISTQ_SESSION names the session (required). The script takes the Linux lock and never releases it: run
# vmlock.sh release when done. It never installs a package. Results go to $OUT/gate/<vm>/<name>/.
# Exit codes: 1 a row missed or the VM is not ready, 2 usage, 3 the control missed (the run says nothing about the
# app), 4 a package is missing, 75 lock held, 76 a Linux VM runs without a lock.
set -euo pipefail

LINUX="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
SSD=/Volumes/Thi2TB
OUT="$SSD/vmpal-build/Histq"
VMPAL_MACHINE='/Applications/VMPal.app/Contents/Helpers/VMPalMachine.app/Contents/MacOS/VMPalMachine'
PACKAGES=(libgtk-4-1 libadwaita-1-0 libwebkitgtk-6.0-4 libvte-2.91-gtk4-0 bubblewrap xdg-dbus-proxy git)

usage() {
  sed -n '4,9p' "${BASH_SOURCE[0]}" | sed 's/^# *//' >&2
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

# --- run in the VM, in the user's session (sent there by in_vm) -----------------------------------

# app <seconds> <option>...: runs the program in the desktop session and stops it after that time.
app() {
  local seconds="$1"
  shift
  systemd-run --user --quiet --wait --pipe --collect ${APP_ENV:+--setenv="$APP_ENV"} \
    timeout "$seconds" "$HOME/$PLACE/histq" "$@" 2>&1 || [[ $? -eq 124 ]]
}

session_property() {
  loginctl show-session "$(loginctl show-user "$(id -un)" -p Display --value)" -p "$1" --value
}

# A VM that has just started signs in by itself after a while.
check_session() {
  local type
  for _ in {1..60}; do
    grep -q '^DISPLAY=' <<<"$(systemctl --user show-environment 2>/dev/null)" && break
    sleep 1
  done
  type="$(session_property Type)"
  [[ $type == "$1" ]] || { echo "not ready: the session is ${type:-missing}, not $1"; return 1; }
  [[ "$(session_property LockedHint)" == no ]] || { echo "not ready: the screen is locked"; return 1; }
}

missing_packages() {
  local package
  for package in "$@"; do
    [[ "$(dpkg-query -W -f='${db:Status-Status}' "$package" 2>/dev/null)" == installed ]] || echo "$package"
  done
}

# An idle screen locks, and a locked one draws nothing.
stay_awake() {
  gsettings get org.gnome.desktop.session idle-delay | sed 's/.* //'
  gsettings set org.gnome.desktop.session idle-delay 0
}

# Says which of WebKit's processes have a process namespace of their own, as its sandbox (bubblewrap) gives them.
check_sandbox() {
  local pid job
  app 8 page &
  job=$!
  sleep 5
  for pid in $(pgrep -x 'WebKitWebProces|WebKitNetworkPr'); do
    echo "sandbox $(cat "/proc/$pid/comm") $(awk '/^NSpid:/ { print (NF > 2 ? "on" : "none") }' "/proc/$pid/status")"
  done
  wait "$job"
}

remove_copies() {
  find Downloads -mindepth 1 -depth \( -path "$PLACE" -o -path "$PLACE/*" -o -path "$PLACE.tar" \) -delete
}

# --- run on the Mac -------------------------------------------------------------------------------

# in_vm <function> [<argument>...]: runs one of the functions above as the desktop's user, from home.
in_vm() {
  local script APP_ENV="${APP_ENV:-}"
  script="set -euo pipefail; cd ~
export XDG_RUNTIME_DIR=/run/user/\$(id -u) DBUS_SESSION_BUS_ADDRESS=unix:path=/run/user/\$(id -u)/bus
$(declare -p PLACE APP_ENV)
$(declare -f app session_property check_session missing_packages stay_awake check_sandbox remove_copies)
$(printf '%q ' "$@")"
  vmpal exec "$VM" --timeout 5m -- /bin/bash -c "$script"
}

# measure <name> <seconds> <option>...: keeps the log and the result of one run.
measure() {
  local name="$1"
  shift
  in_vm app "$@" >"$RESULTS/$name.log"
  sed -n 's/^result //p' "$RESULTS/$name.log" >"$RESULTS/$name.json"
  [[ -s $RESULTS/$name.json ]] || fail "$name gave no result: $(tail -n 5 "$RESULTS/$name.log")"
}

# judge <name> <control, or null>: prints the rows of a scroll run; fails when one missed.
judge() {
  local rows row
  rows="$(jq -nr -f "$LINUX/gate/judge.jq" --slurpfile limits "$LINUX/gate/thresholds.json" \
    --slurpfile run "$RESULTS/$1.json" --argjson control "$2" --argjson commits "$COMMITS" \
    --arg display "$DISPLAY_TYPE")" || fail "$1 can't be judged"
  while IFS= read -r row; do printf '%s\t%s\n' "$row" "$1"; done <<<"$rows" | tee -a "$RESULTS/rows.tsv"
  ! grep -q '^MISS' <<<"$rows"
}

# check_page <guards> <log>: what the page reached by itself; the clicks are for a person or an agent.
check_page() {
  local expected="" found
  [[ $1 != none ]] || expected="background font frame image import inline-script object on-error preload refresh script style "
  found="$(sed -n -E 's/^page hit GET \/([^ ]*) .*/\1/p; s/^page (window opened|download started)$/\1/p' "$2" | LC_ALL=C sort -u |
    tr '\n' ' ')"
  # A connection counts too, whatever it asked for.
  [[ -n $found ]] || found="$(sed -n 's/^page connected$/connection /p' "$2" | head -n 1)"
  # The page tries to leave after 4 seconds: a guarded page that never loaded would not.
  [[ $1 == none ]] || grep -q '^page refused .*/refresh$' "$2" || found="not loaded"
  check "page, guards $1" "$found" "$expected"
}

# check <row> <found> <expected>
check() {
  local verdict=MISS
  [[ $2 != "$3" ]] || verdict=PASS
  printf '%s\t%s\t%s\n' "$verdict" "$1" "$2" | tee -a "$RESULTS/rows.tsv"
}

# crashed <guards> <exit code>: a page that ends the app early is a MISS, and the run goes on.
crashed() {
  check "page, guards $1, stays open" "exit $2" "exit 0"
}

do_limits() {
  jq . "$LINUX/gate/thresholds.json"
  cat <<'END'
The control passes the same limits right before each graph run, or that run does not count.
sandbox      WebKit's web process, which reads the page, runs in its sandbox
page         nothing is reached, no window or download, also without the page's policy; everything is reached
             without the guards. "run" judges what the page does by itself, not the clicks on it
terminal     runs the passwd shell, as a login shell
descriptors  a git child has 0, 1 and 2, and no other besides what it had before GTK started
libraries    nothing missing in the VM (buildvm.sh checks the packages in the rootfs)
END
}

do_packages() {
  local missing
  missing="$(in_vm missing_packages "${PACKAGES[@]}")"
  [[ -z $missing ]] || { echo "missing: ${missing//$'\n'/ }" >&2; exit 4; }
  echo "packages OK"
}

do_deploy() {
  local repo="$1" program="$OUT/out/arm64/histq" tar
  [[ -d $repo/.git && -f $program ]] || fail "deploy: no repo at $repo, or no program: run buildvm.sh arm64 gate"
  tar="$(mktemp -d)/histq-gate.tar"
  # shellcheck disable=SC2064  # the value of now
  trap "rm -rf -- $(printf '%q' "$(dirname "$tar")")" EXIT
  COPYFILE_DISABLE=1 tar -cf "$tar" --no-xattrs --no-mac-metadata -s ',^\.,repo,' \
    -C "$(dirname "$program")" histq -C "$repo" .
  in_vm remove_copies
  vmpal cp "$tar" "$VM:Downloads" >/dev/null
  in_vm eval "mkdir $PLACE && tar -xf $PLACE.tar -C $PLACE && rm $PLACE.tar && du -sh $PLACE"
}

do_run() {
  local run runs control idle found guards repo="$REMOTE_HOME/$PLACE/repo" missed=0
  RESULTS="$OUT/gate/$ROLE/$1"
  [[ ! -e $RESULTS ]] || fail "$RESULTS exists: give the run another name"
  mkdir -p "$RESULTS"
  # The smoke run's repo is small; the gate wants the whole number.
  COMMITS="$(jq -e .commits "$LINUX/gate/thresholds.json")"
  runs="$(jq -e .runs "$LINUX/gate/thresholds.json")"
  idle="$(in_vm stay_awake)"
  # It becomes a part of the trap: only a number, whatever the VM says.
  [[ $idle =~ ^[0-9]+$ ]] || fail "the VM gave no idle delay"
  # shellcheck disable=SC2064  # the value of now
  trap "in_vm gsettings set org.gnome.desktop.session idle-delay $idle" EXIT

  in_vm check_sandbox >"$RESULTS/page-all.log" || crashed all $?
  grep '^sandbox ' "$RESULTS/page-all.log" || true
  # The process that reads the page. WebKit never puts its network process in the sandbox; the log shows both.
  check "sandbox" "$(sed -n 's/^sandbox WebKitWebProces //p' "$RESULTS/page-all.log")" on
  check_page all "$RESULTS/page-all.log"
  for guards in no-policy no-policy-no-proxy none; do
    in_vm app 8 page --guards "$guards" >"$RESULTS/page-$guards.log" || crashed "$guards" $?
    check_page "$guards" "$RESULTS/page-$guards.log"
  done
  APP_ENV=GDK_DEBUG=opengl in_vm app 5 control >"$RESULTS/opengl.log"

  for ((run = 1; run <= runs; run++)); do
    measure "control-$run" 60 control --probe "$SECONDS_PER_RUN"
    judge "control-$run" null || { echo "the control missed: this run does not count"; exit 3; }
    control="$(cat "$RESULTS/control-$run.json")"
    measure "graph-$run" 120 graph --repo "$repo" --probe "$SECONDS_PER_RUN"
    judge "graph-$run" "$control" || missed=1
  done

  measure "terminal" 6 terminal
  found="$(jq -r '.terminal | "\(.program == .realShell) \(.commandLine[0:1])"' "$RESULTS/terminal.json")"
  check "terminal" "$found" "true -"
  measure "descriptors" 60 control --fds
  found="$(jq -r 'def numbers: map(split(" ")[0] | tonumber);
    .fds | "extra \((.now | numbers) - (.beforeGtk | numbers)), missing \([0, 1, 2] - (.now | numbers))"' \
    "$RESULTS/descriptors.json")"
  check "descriptors" "$found" "extra [], missing []"
  in_vm ldd "$PLACE/histq" >"$RESULTS/ldd.log"
  check "libraries missing" "$(grep -c 'not found' "$RESULTS/ldd.log" || true)" 0
  ! grep -q '^MISS' "$RESULTS/rows.tsv" || missed=1
  [[ $missed -eq 0 ]] || fail "gate MISSED in $ROLE: $RESULTS"
  echo "gate OK $ROLE, the clicks on the page not judged: $RESULTS"
}

[[ $# -ge 2 ]] || usage
ROLE="$1" MODE="$2"
shift 2
case "$ROLE" in
  test) SESSION_TYPE=wayland DISPLAY_TYPE=GdkWaylandDisplay ;;
  test-x11) SESSION_TYPE=x11 DISPLAY_TYPE=GdkX11Display ;;
  *) usage ;;
esac
case "$MODE" in
  limits) do_limits; exit ;;
  packages | remove) [[ $# -eq 0 ]] || usage ;;
  deploy | run) [[ $# -eq 1 ]] || usage ;;
  show) [[ $# -ge 2 ]] || usage ;;
  *) usage ;;
esac
[[ -n ${HISTQ_SESSION:-} ]] || { echo "HISTQ_SESSION is required" >&2; exit 2; }
SECONDS_PER_RUN="$(jq .seconds "$LINUX/gate/thresholds.json")"
PLACE=Downloads/histq-gate
VM="$(sed -n "s/^$ROLE=//p" "$SSD/vmpal-build/linux-vms.conf")"
[[ -n $VM ]] || fail "not ready: no $ROLE in linux-vms.conf"

"$LINUX/scripts/vmlock.sh" acquire "gate $ROLE $MODE"
"$LINUX/scripts/vmlock.sh" switch "$VM"
vmpal status "$VM" --json | jq -e '.controller == "free" and (.mask.state // "off") == "off" and .executionAvailable' \
  >/dev/null || fail "not ready: the VM is in use or can't run commands"

case "$MODE" in
  packages) do_packages ;;
  deploy) do_deploy "$1" ;;
  remove) in_vm remove_copies ;;
  run)
    in_vm check_session "$SESSION_TYPE"
    # shellcheck disable=SC2016  # expanded in the VM
    REMOTE_HOME="$(in_vm eval 'echo $HOME')"
    do_run "$1"
    ;;
  show)
    in_vm check_session "$SESSION_TYPE"
    in_vm app "$@"
    ;;
esac
