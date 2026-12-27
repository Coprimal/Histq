# Judges one scroll run: jq -nr -f judge.jq --slurpfile limits thresholds.json --slurpfile run <run>.json
#   --argjson control <the control's result, or null when the run is the control> --argjson commits <number>
#   --arg display <the GDK display the run must have used>
# One line per row: PASS, MISS or INFO, the row, the number, the limit.
def row($name; $value; $limit; $ok):
  "\(if $ok then "PASS" else "MISS" end)\t\($name)\t\($value)\t\($limit)";
def at_most($name; $value; $limit): row($name; $value; "<= \($limit)"; $value != null and $value <= $limit);
def at_least($name; $value; $limit): row($name; $value; ">= \($limit)"; $value != null and $value >= $limit);

$limits[0] as $limit | $run[0].scroll as $scroll | $run[0].environment.display as $used
# A display server that gives no times gives the control none either. A graph alone without them was not shown, and
# GTK then counts an even 16.7 ms.
| ($scroll.framesNotPresented == $scroll.frames
    and ($control == null or $control.scroll.framesNotPresented == $control.scroll.frames)) as $never_presented
| row("display"; $used; $display; $used == $display),
  at_least("seconds"; $scroll.seconds; $limit.seconds),
  at_least("wheel steps"; $scroll.wheelSteps; $limit.wheelSteps),
  at_least("drawn frames"; ($scroll.draws / $scroll.frames * 1000 | round / 1000); $limit.drawnFrames),
  # Every series counts. Only the display's own times may be missing, all of them, and then that is said.
  if $never_presented then "INFO\tpresentation times\tnone\t-"
  else
    at_least("presented frames"; ((1 - $scroll.framesNotPresented / $scroll.frames) * 1000 | round / 1000);
      $limit.presentedFrames)
  end,
  (("frameTime", "beforePaint", "presented") as $series
    | select($series != "presented" or ($never_presented | not))
    | $limit.intervalMs | to_entries[]
    | at_most("\($series) \(.key) ms"; $scroll.intervals[$series][.key]; .value)),
  if $control == null then
    "INFO\twhole draw p95 ms\t\($scroll.wholeDrawMs.p95)\t-"
  else
    at_least("commits"; $run[0].commits; $commits),
    at_most("draw p95 ms"; $scroll.drawMs.p95; $limit.drawP95Ms),
    if $control.scroll.wholeDrawMs.p95 <= $limit.wholeDrawCountsWhenControlP95Ms
    then at_most("whole draw p95 ms"; $scroll.wholeDrawMs.p95; $limit.wholeDrawP95Ms)
    else "INFO\twhole draw p95 ms\t\($scroll.wholeDrawMs.p95)\tnot judged, the control's is \($control.scroll.wholeDrawMs.p95)"
    end
  end
