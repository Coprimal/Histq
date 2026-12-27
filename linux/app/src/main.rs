//! Histq for Linux: for now the app of the UI gate, which shows whether GTK can do what Histq needs.
//!
//! `histq <view> [options]`, with the views `graph`, `diff`, `page`, `terminal` and `control`:
//!
//! - `--repo <path>`: the repo of `graph` and `diff`
//! - `--commit <name>`: the commit of `diff`, HEAD without it
//! - `--guards <all|no-policy|no-policy-no-proxy|none>`: the guards of `page`
//! - `--probe <seconds>`: scroll `graph`, `diff` or `control` for that long, print the numbers and quit
//! - `--fds`: open the page and the terminal beside the view, print what a git child inherits and quit
//!
//! What it finds is printed as lines `result <json>`, `page ...` and `failed ...`.

mod canvas;
mod control;
mod fd_check;
mod git;
mod graph;
mod html_view;
mod palette;
mod probe;
mod spike_diff;
mod terminal;
mod text;
mod window;

use std::path::PathBuf;

use adw::prelude::*;
use gtk::glib;

use html_view::Guards;

const APP_ID: &str = "com.math2it.histq";

#[derive(Clone, Debug, PartialEq)]
struct Options {
    view: String,
    repo: Option<PathBuf>,
    commit: String,
    guards: Guards,
    probe: Option<f64>,
    fds: bool,
}

fn main() -> glib::ExitCode {
    let options = match read_options(std::env::args().skip(1)) {
        Ok(options) => options,
        Err(error) => {
            eprintln!("histq: {error}");
            return glib::ExitCode::from(2);
        }
    };
    // Before GTK opens anything: what the app itself was started with.
    let first_fds = options.fds.then(fd_check::of_git_child);
    // Each run of the gate is a process of its own.
    let app = adw::Application::builder()
        .application_id(APP_ID)
        .flags(gtk::gio::ApplicationFlags::NON_UNIQUE)
        .build();
    app.connect_activate(move |app| {
        // Without a window the app would end before the future has made one.
        let hold = app.hold();
        let run = window::run(app.clone(), options.clone(), first_fds.clone());
        glib::spawn_future_local(async move {
            run.await;
            drop(hold);
        });
    });
    app.run_with_args::<&str>(&[])
}

fn read_options(mut args: impl Iterator<Item = String>) -> Result<Options, String> {
    let mut options = Options {
        view: args.next().unwrap_or_else(|| "graph".into()),
        repo: None,
        commit: "HEAD".into(),
        guards: Guards::All,
        probe: None,
        fds: false,
    };
    while let Some(name) = args.next() {
        if name == "--fds" {
            options.fds = true;
            continue;
        }
        let value = args.next().ok_or(format!("{name} needs a value"))?;
        match &*name {
            "--repo" => options.repo = Some(value.into()),
            "--commit" => options.commit = value,
            "--probe" => {
                let seconds = value.parse().ok().filter(|seconds| *seconds > 0.0);
                options.probe = Some(seconds.ok_or("--probe needs seconds")?);
            }
            "--guards" => {
                options.guards = match &*value {
                    "all" => Guards::All,
                    "no-policy" => Guards::NoPolicy,
                    "no-policy-no-proxy" => Guards::NoPolicyNoProxy,
                    "none" => Guards::None,
                    _ => return Err(format!("unknown guards {value}")),
                }
            }
            _ => return Err(format!("unknown option {name}")),
        }
    }
    Ok(options)
}
