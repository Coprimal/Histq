//! A terminal that runs the user's shell.

use std::path::Path;
use std::{env, fs};

use gtk::glib;
use serde_json::{Value, json};
use vte::prelude::*;

/// A terminal with the shell of the passwd file, as a login shell.
pub async fn open() -> Result<(vte::Terminal, Value), String> {
    // SAFETY: gives a new string that the caller frees, or NULL.
    let shell: Option<glib::GString> =
        unsafe { glib::translate::from_glib_full(vte::ffi::vte_get_user_shell()) };
    let shell = shell.ok_or("no shell in the passwd file")?;
    let name = Path::new(&*shell).file_name().unwrap_or_default();
    let zero = format!("-{}", name.to_string_lossy());

    let terminal = vte::Terminal::builder().hexpand(true).vexpand(true).build();
    let home = env::var("HOME").ok();
    let pid = terminal
        .spawn_future(
            vte::PtyFlags::DEFAULT,
            home.as_deref(),
            // With this flag the second one is what the shell sees as its own name: a dash asks for a login shell.
            &[&shell, &zero],
            &[],
            glib::SpawnFlags::FILE_AND_ARGV_ZERO,
            || (),
            10_000,
        )
        .await
        .map_err(|error| error.to_string())?;
    let read = |what: &str| fs::read(format!("/proc/{}/{what}", pid.0)).unwrap_or_default();
    let command_line = String::from_utf8_lossy(&read("cmdline")).replace('\0', " ");
    let program = fs::read_link(format!("/proc/{}/exe", pid.0)).unwrap_or_default();
    let result = json!({
        "shell": &*shell,
        "program": program,
        "commandLine": command_line.trim_end(),
        "realShell": fs::canonicalize(&*shell).unwrap_or_default(),
    });
    Ok((terminal, result))
}
