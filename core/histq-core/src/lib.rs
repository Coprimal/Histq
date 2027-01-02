//! Histq's shared core: drives the installed git and holds the history.

pub mod authors;
pub mod base;
pub mod commit_search;
pub mod diff;
pub mod editable;
pub mod fuzzy;
pub mod git_env;
pub mod graph;
pub mod hosting;
pub mod hostkey;
pub mod icons;
pub mod log_queries;
pub mod log_store;
#[cfg(unix)]
pub mod login_shell;
pub mod markdown;
pub mod merge;
pub mod ops;
pub mod process;
pub mod read;
pub mod repo_paths;
pub mod shortcuts;
pub mod ssh_key;
pub mod state;
pub mod syntax;
pub mod tabs;
pub mod toolchain;

/// How text is compared, where the two apps have always differed. The host chooses.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum TextRules {
    /// As Swift's `String`: canonically equal characters are equal, a letter is whatever Unicode calls alphabetic, and
    /// lowercasing may give more than one character.
    Canonical,
    /// As .NET: code point by code point, a letter is one by its category, and lowercasing keeps the length.
    Ordinal,
}

// Cargo compares file dates, so it misses a source put back with its old date, and scripts/build-core.sh would label the
// library with the wrong hash. Reading the hash makes Cargo compile this crate again whenever the hash changes.
const _: Option<&str> = option_env!("HISTQ_CORE_HASH");
