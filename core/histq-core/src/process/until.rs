//! Reads the output of a command only up to a marker. `GitCommand::stream` waits for the exit, which a login shell may
//! put off for as long as it likes.

use super::{
    Cancel, CancelToken, Event, GitCommand, QUEUED_READS, Source, read_all, spawn_thread, sys,
};
use std::io;
use std::iter;
use std::sync::Arc;
use std::sync::mpsc::{SyncSender, sync_channel};
use std::time::{Duration, Instant};

/// Far more than an environment can hold.
const MAX_BYTES: usize = 4 * 1024 * 1024;

/// Runs `command` without stdin and stderr, and gives its stdout until that holds `marker`: less when it ends, takes
/// longer than `timeout`, writes far too much or is cancelled. Waits neither for the exit nor for the end of the output,
/// which a daemon that the command started can hold open. The command itself then gets SIGTERM and is reaped once it
/// ends. An interactive shell ignores the signal, so slow rc files can still run to their end, and what they prepare is there
/// the next time.
pub(crate) fn read_until(
    mut command: GitCommand,
    marker: &[u8],
    timeout: Duration,
    cancel: &CancelToken,
) -> io::Result<Vec<u8>> {
    let deadline = Instant::now() + timeout;
    command.discards_stderr = true;
    let spawned = sys::spawn(&command)?;
    let _end = EndInBackground(Arc::new(spawned.process));
    let mut pipes = sys::Pipes::new();
    pipes.open()?;
    let pipe = pipes.reader(spawned.stdout);
    let (sender, events) = sync_channel(QUEUED_READS);
    let wake = Arc::new(Wake(sender.clone()));
    let body = move || read_all(pipe, Source::Stdout, &sender);
    let thread = spawn_thread("histq-shell-read", body)?;
    cancel.attach(wake.clone());

    let mut output = Vec::new();
    while !cancel.is_cancelled() && output.len() <= MAX_BYTES {
        let left = deadline.saturating_duration_since(Instant::now());
        if left.is_zero() {
            break;
        }
        // Anything else is the end of the output, the timeout or a cancel.
        let Ok(Event::Output(_, bytes)) = events.recv_timeout(left) else {
            break;
        };
        // The marker can come in two parts.
        let start = output.len().saturating_sub(marker.len());
        output.extend_from_slice(&bytes);
        let mut parts = output[start..].windows(marker.len());
        if parts.any(|part| part == marker) {
            break;
        }
    }
    cancel.detach(&wake);
    // Closing the channel first lets a reader that waits for room in it end.
    drop(events);
    sys::end_pipe_threads(&mut pipes, iter::once(thread));
    Ok(output)
}

/// Lets a cancel end the wait for output.
struct Wake(SyncSender<Event>);

impl Cancel for Wake {
    fn cancel(self: Arc<Self>) {
        // With a full queue nobody waits, and the token is looked at after the next read.
        let _ = self.0.try_send(Event::Eof);
    }
}

/// On every way out. The wait for the end holds nobody up.
struct EndInBackground(Arc<sys::Process>);

impl Drop for EndInBackground {
    fn drop(&mut self) {
        self.0.signal(libc::SIGTERM);
        let process = self.0.clone();
        // Without a thread it is reaped when the app ends.
        let _ = spawn_thread("histq-shell-end", move || {
            process.release();
        });
    }
}
