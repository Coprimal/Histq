//! The write lane of a repository: one write at a time, in the order they entered.
//!
//! The queue alone says whose turn it is, the ticket at its front, so no turn is ever handed over and none can get lost
//! or come twice.

use std::collections::VecDeque;
use std::sync::{Arc, Condvar, Mutex, PoisonError};

use super::{Cancel, CancelToken, lock};

#[derive(Clone, Default)]
pub struct Lane(Arc<Queue>);

/// The tickets in the order they entered. Each has a signal of its own, which also tells it from the others.
type Queue = Mutex<VecDeque<Arc<Condvar>>>;

/// A place in a lane. Dropping it leaves the lane, whether it waited or had its turn, and wakes the next one. It does not
/// need the `Lane` it came from.
pub struct Ticket(Arc<Place>);

/// Waits for the turn of a ticket without keeping its place.
pub struct Turn(Arc<Place>);

struct Place {
    queue: Arc<Queue>,
    signal: Arc<Condvar>,
}

/// Why a wait ended without the turn.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum NoTurn {
    /// The ticket still has its place.
    Cancelled,
    /// The ticket left the lane.
    Left,
}

impl Lane {
    pub fn new() -> Self {
        Self::default()
    }

    /// Takes the place behind all others, at once.
    pub fn enter(&self) -> Ticket {
        let signal = Arc::new(Condvar::new());
        lock(&self.0).push_back(signal.clone());
        Ticket(Arc::new(Place {
            queue: self.0.clone(),
            signal,
        }))
    }
}

impl Ticket {
    /// Once true, it stays so.
    pub fn has_turn(&self) -> bool {
        self.0.position(&lock(&self.0.queue)) == Some(0)
    }

    pub fn turn(&self) -> Turn {
        Turn(self.0.clone())
    }
}

impl Drop for Ticket {
    fn drop(&mut self) {
        let mut queue = lock(&self.0.queue);
        if let Some(position) = self.0.position(&queue) {
            queue.remove(position);
        }
        // Its own waiter, and the next one, which may be first now.
        self.0.signal.notify_all();
        if let Some(next) = queue.front() {
            next.notify_all();
        }
    }
}

impl Turn {
    /// Returns when the ticket is first. After a cancel it never returns `Ok`, also when both come together.
    pub fn wait(&self, cancel: &CancelToken) -> Result<(), NoTurn> {
        cancel.attach(self.0.clone());
        let is_waiting = |queue: &mut VecDeque<Arc<Condvar>>| {
            // The token's lock is only ever taken inside the lane's, never the other way round.
            !cancel.is_cancelled() && self.0.position(queue).is_some_and(|position| position > 0)
        };
        let queue = (self.0.signal)
            .wait_while(lock(&self.0.queue), is_waiting)
            .unwrap_or_else(PoisonError::into_inner);
        let position = self.0.position(&queue);
        drop(queue);
        cancel.detach(&self.0);
        if cancel.is_cancelled() {
            return Err(NoTurn::Cancelled);
        }
        position.map(|_| ()).ok_or(NoTurn::Left)
    }
}

impl Place {
    fn position(&self, queue: &VecDeque<Arc<Condvar>>) -> Option<usize> {
        queue
            .iter()
            .position(|signal| Arc::ptr_eq(signal, &self.signal))
    }
}

impl Cancel for Place {
    fn cancel(self: Arc<Self>) {
        // Under the lock: the waiter has either seen the cancel or already waits for this signal.
        let _queue = lock(&self.queue);
        self.signal.notify_all();
    }
}
