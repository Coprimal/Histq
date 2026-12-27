//! A host's HTML in a WebKit view that is locked down like a read-only page, as `HostedHtmlView.cs` on Windows: no
//! script, no request, no way to leave the page.

use std::cell::Cell;
use std::io::{BufRead, BufReader, Write};
use std::net::{TcpListener, TcpStream};
use std::{fs, process, thread};

use gtk::glib;
use webkit::prelude::*;
use webkit::{NavigationPolicyDecision, NetworkProxyMode, NetworkProxySettings};

const POLICY: &str = "default-src 'none'; script-src 'none'; object-src 'none'; img-src 'none'; \
    style-src 'unsafe-inline'; form-action 'none'; base-uri 'none'";
const PAGE: &str = include_str!("../../gate/page.html");
/// Nothing listens there: whatever gets past the other guards reaches no server.
const REFUSING_PROXY: &str = "http://127.0.0.1:1";
const BLOCK_ALL: &str = r#"[{"trigger": {"url-filter": ".*"}, "action": {"type": "block"}}]"#;

/// Which guards are up. Only `All` is for an app: the others show what each guard does.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Guards {
    All,
    /// Without the page's Content-Security-Policy.
    NoPolicy,
    /// Without the page's policy and without the proxy: the filter and the navigation policy are on their own.
    NoPolicyNoProxy,
    /// None at all: every vector of the page has to reach the listener.
    None,
}

/// The test page. Every try to leave it or to load something is printed as a line `page ...`.
pub async fn test_page(guards: Guards) -> Result<webkit::WebView, String> {
    let policy = format!(r#"<meta http-equiv="Content-Security-Policy" content="{POLICY}">"#);
    let page = PAGE.replace("ORIGIN", &listen().map_err(|error| error.to_string())?);
    let page = match guards {
        Guards::All => page.replace("<!-- CSP -->", &policy),
        _ => page,
    };
    if guards == Guards::None {
        let view = open_view();
        view.load_html(&page, None);
        return Ok(view);
    }
    let view = locked_view(guards != Guards::NoPolicyNoProxy).await?;
    view.load_html(&page, None);
    Ok(view)
}

/// A view without guards, that opens windows and starts downloads as a browser does.
fn open_view() -> webkit::WebView {
    let view = webkit::WebView::new();
    view.connect_create(|view, _| {
        println!("page window opened");
        let window = webkit::WebView::builder().related_view(view).build();
        Some(window.upcast())
    });
    let session = view.network_session().expect("every view has a session");
    session.connect_download_started(|_, download| {
        println!("page download started");
        download.cancel();
    });
    view
}

async fn locked_view(has_proxy: bool) -> Result<webkit::WebView, String> {
    let session = webkit::NetworkSession::new_ephemeral();
    if has_proxy {
        let proxy = NetworkProxySettings::new(Some(REFUSING_PROXY), &[]);
        session.set_proxy_settings(NetworkProxyMode::Custom, Some(&proxy));
    }
    session.connect_download_started(|_, download| {
        println!("page download cancelled");
        download.cancel();
    });
    let settings = webkit::Settings::builder()
        .enable_javascript(false)
        .enable_javascript_markup(false)
        .auto_load_images(false)
        .enable_dns_prefetching(false)
        .enable_html5_database(false)
        .enable_html5_local_storage(false)
        .enable_media(false)
        .enable_webaudio(false)
        .enable_webgl(false)
        .enable_page_cache(false)
        .enable_back_forward_navigation_gestures(false)
        .build();
    let content = webkit::UserContentManager::new();
    content.add_filter(&block_all().await?);
    let view = webkit::WebView::builder()
        .network_session(&session)
        .settings(&settings)
        .user_content_manager(&content)
        .build();

    // The view's own load comes first; no other one is let through.
    let is_loaded = Cell::new(false);
    view.connect_decide_policy(move |_, decision, _| {
        let action = decision.downcast_ref::<NavigationPolicyDecision>();
        let action = action.and_then(NavigationPolicyDecision::navigation_action);
        let uri = action
            .and_then(|action| action.request())
            .and_then(|request| request.uri());
        if uri.as_deref() == Some("about:blank") && !is_loaded.replace(true) {
            decision.use_();
        } else {
            println!("page refused {}", uri.unwrap_or_default());
            decision.ignore();
        }
        true
    });
    view.connect_create(|_, _| {
        println!("page window refused");
        None
    });
    view.connect_permission_request(|_, request| {
        request.deny();
        true
    });
    view.connect_context_menu(|_, _, _| true);
    Ok(view)
}

/// A filter that blocks every load. WebKit compiles it into a folder; it is made anew for every view of the gate.
async fn block_all() -> Result<webkit::UserContentFilter, String> {
    let folder = glib::user_runtime_dir().join(format!("histq-filter-{}", process::id()));
    let store = webkit::UserContentFilterStore::new(&folder.to_string_lossy());
    let rules = glib::Bytes::from_static(BLOCK_ALL.as_bytes());
    let filter = store.save_future("block-all", &rules).await;
    // The view keeps the filter in memory.
    let _ = store.remove_future("block-all").await;
    let _ = fs::remove_dir(&folder);
    filter.map_err(|error| error.to_string())
}

/// Starts a server that prints what it is asked for and gives its origin. Its answers leave the page where it is, so
/// that the next link can be clicked.
fn listen() -> std::io::Result<String> {
    let listener = TcpListener::bind(("127.0.0.1", 0))?;
    let origin = format!("http://{}", listener.local_addr()?);
    thread::spawn(move || {
        for stream in listener.incoming().flatten() {
            // Said at once: a connection may stay open without asking for anything.
            println!("page connected");
            thread::spawn(move || answer(&stream));
        }
    });
    Ok(origin)
}

fn answer(mut stream: &TcpStream) {
    let mut request = String::new();
    if !matches!(BufReader::new(stream).read_line(&mut request), Ok(1..)) {
        return;
    }
    println!("page hit {}", request.trim());
    let answer = if request.contains("/download ") {
        "200 OK\r\nContent-Disposition: attachment\r\nContent-Length: 0"
    } else {
        "204 No Content"
    };
    let answer = format!("HTTP/1.1 {answer}\r\nConnection: close\r\n\r\n");
    let _ = stream.write_all(answer.as_bytes());
}
