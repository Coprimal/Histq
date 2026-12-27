//! The window of the gate: one view, and what it finds as printed lines.

use std::time::Duration;
use std::{fs, thread};

use adw::prelude::*;
use gtk::glib;
use serde_json::{Value, json};

use crate::canvas::Canvas;
use crate::control::ControlRows;
use crate::graph::GraphRows;
use crate::{Options, fd_check, graph, html_view, probe, spike_diff, terminal};

/// The time a new window gets to settle before it is measured.
const SETTLE: Duration = Duration::from_secs(2);

pub async fn run(
    app: adw::Application,
    options: Options,
    first_fds: Option<Result<Vec<String>, String>>,
) {
    let is_probe = options.probe.is_some() || options.fds;
    if let Err(error) = show(&app, &options, first_fds).await {
        println!("failed {error}");
        app.quit();
    } else if is_probe {
        app.quit();
    }
}

async fn show(
    app: &adw::Application,
    options: &Options,
    first_fds: Option<Result<Vec<String>, String>>,
) -> Result<(), String> {
    // Set back when the function ends; until then the window is alive without a widget in it.
    let content = gtk::Box::new(gtk::Orientation::Vertical, 0);
    content.append(&adw::HeaderBar::new());
    let window = adw::ApplicationWindow::builder()
        .application(app)
        .title(format!("Histq {}", options.view))
        // The least size, which the desktop keeps to: it makes a default size smaller as it likes.
        .width_request(1600)
        .height_request(1000)
        .content(&content)
        .build();
    adw::StyleManager::default().set_color_scheme(adw::ColorScheme::ForceDark);
    window.present();

    let canvas = Canvas::new();
    let repo = options.repo.clone().ok_or("--repo is missing");
    let mut found = json!({"view": options.view});
    match &*options.view {
        "graph" => {
            content.append(&canvas);
            let (store, time) = graph::load(repo?).await?;
            found["commits"] = store.len().into();
            found["lanes"] = store.lanes().into();
            found["loadMs"] = (time.as_millis() as u64).into();
            canvas.set_rows(GraphRows::new(store));
        }
        "diff" => {
            content.append(&canvas);
            let rows = spike_diff::load(repo?, options.commit.clone()).await?;
            canvas.set_rows(rows);
            found["contentHeight"] = canvas.content_height().into();
        }
        "control" => {
            content.append(&canvas);
            canvas.set_rows(ControlRows);
        }
        "page" => {
            let page = html_view::test_page(options.guards).await?;
            page.set_vexpand(true);
            content.append(&page);
            found["guards"] = format!("{:?}", options.guards).into();
        }
        "terminal" => {
            let (terminal, shell) = terminal::open().await?;
            content.append(&terminal);
            terminal.grab_focus();
            found["terminal"] = shell;
        }
        view => return Err(format!("unknown view {view}")),
    }
    if let Some(first) = first_fds {
        content.append(&html_view::test_page(options.guards).await?);
        content.append(&terminal::open().await?.0);
        glib::timeout_future(SETTLE).await;
        found["fds"] = json!({"beforeGtk": first?, "now": fd_check::of_git_child()?});
    }
    if let Some(seconds) = options.probe {
        glib::timeout_future(SETTLE).await;
        found["scroll"] = probe::run(&canvas, seconds).await;
    }
    found["environment"] = environment(&window);
    println!("result {found}");
    Ok(())
}

fn environment(window: &adw::ApplicationWindow) -> Value {
    let display = gtk::prelude::WidgetExt::display(window);
    let surface = window.surface();
    let monitor = surface
        .as_ref()
        .and_then(|surface| display.monitor_at_surface(surface));
    let status = fs::read_to_string("/proc/self/status").unwrap_or_default();
    let peak = status.lines().find_map(|line| line.strip_prefix("VmHWM:"));
    let renderer = window.renderer();
    json!({
        "gtk": format!("{}.{}.{}", gtk::major_version(), gtk::minor_version(), gtk::micro_version()),
        "display": display.type_().name(),
        "renderer": renderer.map(|renderer| renderer.type_().name()),
        "scale": surface.map(|surface| surface.scale()),
        "refreshMilliHz": monitor.as_ref().map(MonitorExt::refresh_rate),
        "monitor": monitor.map(|monitor| [monitor.geometry().width(), monitor.geometry().height()]),
        "window": [window.width(), window.height()],
        "processors": thread::available_parallelism().map_or(0, usize::from),
        "peakMemory": peak.map(str::trim),
    })
}
