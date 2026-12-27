//! Histq for Linux: for now the app of the UI gate, which shows whether GTK can do what Histq needs.

use adw::prelude::*;
use histq_core::login_shell;
use webkit::prelude::*;

const APP_ID: &str = "com.math2it.histq";

fn main() -> gtk::glib::ExitCode {
    let app = adw::Application::builder().application_id(APP_ID).build();
    app.connect_activate(show_window);
    app.run()
}

fn show_window(app: &adw::Application) {
    let page = webkit::WebView::builder().vexpand(true).build();
    page.load_html("<p>Histq</p>", None);
    let terminal = vte::Terminal::builder().vexpand(true).build();
    let content = gtk::Box::new(gtk::Orientation::Vertical, 0);
    content.append(&adw::HeaderBar::new());
    content.append(&gtk::Label::new(Some(&login_shell::merged_path(
        "/usr/bin",
    ))));
    content.append(&page);
    content.append(&terminal);
    adw::ApplicationWindow::builder()
        .application(app)
        .title("Histq")
        .default_width(1600)
        .default_height(1000)
        .content(&content)
        .build()
        .present();
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_app_id_is_valid() {
        assert!(gtk::gio::Application::id_is_valid(APP_ID));
    }
}
