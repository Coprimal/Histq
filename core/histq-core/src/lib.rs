//! Histq's shared core: drives the installed git and holds the history.

pub mod log_store;
pub mod process;

// Cargo compares file dates, so it misses a source put back with its old date, and scripts/build-core.sh would label the
// library with the wrong hash. Reading the hash makes Cargo compile this crate again whenever the hash changes.
const _: Option<&str> = option_env!("HISTQ_CORE_HASH");
