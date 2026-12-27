//! The scroll probe of the UI gate, the same as on Windows (`ScrollProbeAsync` in `SpikeHarness.cs`): the view scrolls
//! at a fixed speed, wheel notches are spread over the run, and every frame is timed.

use std::cell::{Cell, RefCell};
use std::rc::Rc;
use std::time::Duration;

use futures_channel::oneshot;
use gtk::prelude::*;
use gtk::{gdk, glib};
use serde_json::{Value, json};

use crate::canvas::{Canvas, Draw};

const ROWS_PER_SECOND: f64 = 2000.0;
const WHEEL_STEPS: u32 = 200;
const WHEEL_ROWS: f64 = 3.0;
/// How long the last frames may take to be shown after the run.
const LAST_FRAMES: Duration = Duration::from_millis(500);

/// One frame, all times in microseconds of the monotonic clock.
#[derive(Default)]
struct Frame {
    counter: i64,
    /// The time the frame clock gives the frame.
    frame_time: i64,
    before_paint: i64,
    /// When the display showed it; `None` when the display server never said.
    presented: Option<i64>,
}

#[derive(Default)]
struct Run {
    frames: RefCell<Vec<Frame>>,
    before_paint: Cell<i64>,
    after_paint: RefCell<Vec<i64>>,
    direction: Cell<f64>,
    wheel_sent: Cell<u32>,
}

/// Scrolls `canvas` for `seconds` and gives the numbers of the run.
pub async fn run(canvas: &Canvas, seconds: f64) -> Value {
    let clock = canvas.frame_clock().expect("the canvas is not shown");
    let run = Rc::new(Run {
        direction: Cell::new(1.0),
        ..Run::default()
    });
    let handlers = [
        clock.connect_before_paint(glib::clone!(
            #[strong]
            run,
            move |_| run.before_paint.set(glib::monotonic_time())
        )),
        clock.connect_after_paint(glib::clone!(
            #[strong]
            run,
            move |_| run.after_paint.borrow_mut().push(glib::monotonic_time())
        )),
    ];
    canvas.take_draws();

    let (done, finished) = oneshot::channel();
    let done = Cell::new(Some(done));
    // A tick comes once per frame, before its draw: a step waits for the draw of the one before.
    canvas.add_tick_callback(glib::clone!(
        #[strong]
        run,
        move |canvas, clock| {
            if run.step(canvas, clock, seconds) {
                return glib::ControlFlow::Continue;
            }
            if let Some(done) = done.take() {
                let _ = done.send(());
            }
            glib::ControlFlow::Break
        }
    ));
    let _ = finished.await;
    glib::timeout_future(LAST_FRAMES).await;
    run.read_presented(&clock);
    for handler in handlers {
        clock.disconnect(handler);
    }
    run.result(&canvas.take_draws())
}

impl Run {
    /// The step of one frame; false once the run is over.
    fn step(&self, canvas: &Canvas, clock: &gdk::FrameClock, seconds: f64) -> bool {
        self.read_presented(clock);
        let now = clock.frame_time();
        let mut frames = self.frames.borrow_mut();
        let since =
            |frame: Option<&Frame>| frame.map_or(0, |frame| now - frame.frame_time) as f64 / 1e6;
        let (elapsed, passed) = (since(frames.first()), since(frames.last()));
        frames.push(Frame {
            counter: clock.frame_counter(),
            frame_time: now,
            before_paint: self.before_paint.get(),
            presented: None,
        });

        if canvas.is_at_end() {
            self.direction.set(-1.0);
        } else if canvas.is_at_top() {
            self.direction.set(1.0);
        }
        let row = self.direction.get() * canvas.row_height();
        canvas.scroll_by(row * ROWS_PER_SECOND * passed);
        let due = (f64::from(WHEEL_STEPS) * elapsed / seconds) as u32;
        while self.wheel_sent.get() < due.min(WHEEL_STEPS) {
            canvas.scroll_by(row * WHEEL_ROWS);
            self.wheel_sent.set(self.wheel_sent.get() + 1);
        }
        elapsed < seconds
    }

    /// The clock keeps only the last frames, so their times are read during the run.
    fn read_presented(&self, clock: &gdk::FrameClock) {
        for frame in self.frames.borrow_mut().iter_mut().rev() {
            if frame.presented.is_some() || frame.counter < clock.history_start() {
                break;
            }
            let timings = clock.timings(frame.counter);
            frame.presented = timings
                .filter(|timings| timings.is_complete() && timings.presentation_time() > 0)
                .map(|timings| timings.presentation_time());
        }
    }

    fn result(&self, draws: &[Draw]) -> Value {
        let frames = self.frames.borrow();
        let ends = frames.first().zip(frames.last());
        let length = ends.map(|(first, last)| last.frame_time - first.frame_time);
        let after_paint = self.after_paint.borrow();
        // The draw of a frame and the end of its paint: the first one after the draw.
        let whole = draws.iter().filter_map(|draw| {
            let end = after_paint.partition_point(|&end| end < draw.start);
            Some(after_paint.get(end)? - draw.start)
        });
        let all = |time: fn(&Frame) -> i64| intervals(frames.iter().map(time));
        let presented: Vec<i64> = frames.iter().filter_map(|frame| frame.presented).collect();
        json!({
            "seconds": length.map(|length| length as f64 / 1e6),
            "rowsPerSecond": ROWS_PER_SECOND,
            "wheelSteps": self.wheel_sent.get(),
            "frames": frames.len(),
            "draws": draws.len(),
            "intervals": {
                "frameTime": all(|frame| frame.frame_time),
                "beforePaint": all(|frame| frame.before_paint),
                "presented": intervals(presented.iter().copied()),
            },
            "framesNotPresented": frames.len() - presented.len(),
            "drawMs": stats(draws.iter().map(|draw| draw.end - draw.start).collect()),
            "wholeDrawMs": stats(whole.collect()),
        })
    }
}

/// The time between neighbours, without the first interval: it can reach back before the run.
fn intervals(times: impl Iterator<Item = i64> + Clone) -> Value {
    let next = times.clone().skip(1);
    stats(
        times
            .zip(next)
            .skip(1)
            .map(|(from, to)| to - from)
            .collect(),
    )
}

/// Median, 95th percentile and longest of times in microseconds, in milliseconds.
fn stats(mut times: Vec<i64>) -> Value {
    times.sort_unstable();
    let at = |p| percentile(&times, p).map(|time| time as f64 / 1e3);
    json!({"count": times.len(), "median": at(0.5), "p95": at(0.95), "max": at(1.0)})
}

/// The Windows formula: the value at `ceil(p * n) - 1`.
fn percentile(sorted: &[i64], p: f64) -> Option<i64> {
    let at = (p * sorted.len() as f64).ceil() as usize;
    sorted.get(at.saturating_sub(1)).copied()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_numbers_are_those_of_the_windows_probe() {
        // 1..=30 ms after a first interval of 500 ms, which does not count.
        let mut times = vec![0, 500_000];
        for ms in (1..=30).rev() {
            times.push(times.last().unwrap() + ms * 1000);
        }
        let expected = json!({"count": 30, "median": 15.0, "p95": 29.0, "max": 30.0});
        assert_eq!(intervals(times.into_iter()), expected);
        let nothing = json!({"count": 0, "median": null, "p95": null, "max": null});
        assert_eq!(intervals([7].into_iter()), nothing);
    }
}
