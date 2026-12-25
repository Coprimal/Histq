//! The write lane: one at a time, in the order they entered, whatever waits, cancels and leaves meanwhile.

use std::sync::Mutex;
use std::sync::atomic::{AtomicU32, Ordering};
use std::sync::mpsc::{Receiver, channel};
use std::thread;
use std::time::Duration;

use histq_core::process::{CancelToken, Lane, NoTurn, Ticket};

type Waiting = Receiver<Result<(), NoTurn>>;

/// Waits for the turn on a thread of its own.
fn start_wait(ticket: &Ticket, cancel: &CancelToken) -> Waiting {
    let (turn, cancel) = (ticket.turn(), cancel.clone());
    let (sender, waiting) = channel();
    thread::spawn(move || sender.send(turn.wait(&cancel)));
    waiting
}

/// A lost turn fails the test instead of hanging it.
fn end(waiting: &Waiting) -> Result<(), NoTurn> {
    let result = waiting.recv_timeout(Duration::from_secs(20));
    result.expect("the turn never came")
}

fn wait(ticket: &Ticket, cancel: &CancelToken) -> Result<(), NoTurn> {
    end(&start_wait(ticket, cancel))
}

fn enter_three() -> [Ticket; 3] {
    // The tickets do not need the lane they came from.
    let lane = Lane::new();
    [(); 3].map(|()| lane.enter())
}

#[test]
fn tickets_have_their_turn_in_the_order_they_entered() {
    const TICKETS: usize = 40;
    for round in 0..50 {
        let lane = Lane::new();
        let mut tickets: Vec<_> = (0..TICKETS).map(|_| lane.enter()).enumerate().collect();
        drop(lane);
        // They start to wait in another order.
        tickets.rotate_left(round % TICKETS);
        tickets.reverse();
        let (order, inside) = (Mutex::new(Vec::new()), AtomicU32::new(0));
        thread::scope(|scope| {
            for (number, ticket) in tickets {
                let (order, inside) = (&order, &inside);
                scope.spawn(move || {
                    wait(&ticket, &CancelToken::new()).unwrap();
                    assert!(ticket.has_turn());
                    assert_eq!(inside.fetch_add(1, Ordering::SeqCst), 0, "two at once");
                    order.lock().unwrap().push(number);
                    inside.fetch_sub(1, Ordering::SeqCst);
                });
            }
        });
        let order = order.into_inner().unwrap();
        assert_eq!(order, (0..TICKETS).collect::<Vec<_>>());
    }
}

#[test]
fn only_the_first_ticket_has_the_turn_at_once() {
    let lane = Lane::new();
    let (first, second) = (lane.enter(), lane.enter());
    assert!(first.has_turn() && !second.has_turn());
    assert_eq!(wait(&first, &CancelToken::new()), Ok(()));
    drop(first);
    assert!(second.has_turn());
    drop(second);
    assert!(lane.enter().has_turn());
}

#[test]
fn a_cancelled_wait_leaves_the_ticket_in_the_lane() {
    let [first, second, third] = enter_three();
    let cancel = CancelToken::new();
    let waiting = start_wait(&second, &cancel);
    thread::sleep(Duration::from_millis(20));
    assert!(waiting.try_recv().is_err());
    cancel.cancel();
    assert_eq!(end(&waiting), Err(NoTurn::Cancelled));
    drop(first);
    assert!(second.has_turn() && !third.has_turn());
    // Cancelled before the wait, although the turn is there.
    assert_eq!(wait(&second, &cancel), Err(NoTurn::Cancelled));
    assert_eq!(wait(&second, &CancelToken::new()), Ok(()));
    drop(second);
    assert_eq!(wait(&third, &CancelToken::new()), Ok(()));
}

#[test]
fn a_cancel_that_meets_the_turn_loses_nothing() {
    for round in 0..500 {
        let [first, second, third] = enter_three();
        let cancel = CancelToken::new();
        let waiting = start_wait(&second, &cancel);
        let next = start_wait(&third, &CancelToken::new());
        let canceller = cancel.clone();
        let cancelling = thread::spawn(move || {
            thread::sleep(Duration::from_micros(round % 100));
            canceller.cancel();
        });
        thread::sleep(Duration::from_micros(50));
        drop(first);
        assert_ne!(end(&waiting), Err(NoTurn::Left));
        assert!(second.has_turn() && !third.has_turn());
        drop(second);
        assert_eq!(end(&next), Ok(()));
        cancelling.join().unwrap();
    }
}

#[test]
fn a_ticket_that_leaves_while_it_waits_does_not_block_the_lane() {
    for round in 0..100 {
        let [first, second, third] = enter_three();
        let waiting = start_wait(&second, &CancelToken::new());
        thread::sleep(Duration::from_micros(round));
        drop(second);
        assert_eq!(end(&waiting), Err(NoTurn::Left));
        assert!(!third.has_turn());
        let next = start_wait(&third, &CancelToken::new());
        drop(first);
        assert_eq!(end(&next), Ok(()));
    }
}
