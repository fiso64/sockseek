//! Sockseek as a desktop application: a window on a Sockseek daemon's own web UI,
//! a tray icon the app lives in while the window is closed, and native
//! notifications. The served pages reach this process only for the desktop options
//! their settings show.
#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

mod connection;
mod notifications;
mod page;
mod tray;

use connection::{OwnedDaemon, Settings};
use serde::Serialize;
use std::{sync::Mutex, time::{Duration, Instant}};
use tauri::{
    webview::NewWindowResponse,
    AppHandle, Emitter, Manager, RunEvent, State, Url, WebviewUrl, WebviewWindowBuilder, WindowEvent,
};
use tauri_plugin_opener::OpenerExt;

/// Passed by the login item, so that starting with the computer opens no window.
const IN_TRAY: &str = "--in-tray";

enum Phase {
    Connecting,
    Connected,
    Failed(String),
}

struct Session {
    settings: Settings,
    phase: Phase,
    daemon: Option<OwnedDaemon>,
    /// Connecting, then watching for notifications. Replaced when the connection changes.
    task: Option<tauri::async_runtime::JoinHandle<()>>,
    /// Where the window was when it closed or left for the connection page, to return there.
    last_page: Option<Url>,
    /// The transfers of the Sockseek shown, as last read.
    activity: notifications::Activity,
}

type Shared = Mutex<Session>;

#[derive(Serialize)]
struct Status {
    phase: &'static str,
    error: Option<String>,
    server: Option<String>,
}

#[tauri::command]
fn status(session: State<Shared>) -> Status {
    let session = session.lock().unwrap();
    let (phase, error) = match &session.phase {
        Phase::Connecting => ("connecting", None),
        Phase::Connected => ("connected", None),
        Phase::Failed(error) => ("failed", Some(error.clone())),
    };
    Status { phase, error, server: session.settings.server.clone() }
}

/// Saves where to connect and connects there instead.
#[tauri::command]
fn connect(app: AppHandle, session: State<Shared>, server: Option<String>) -> Result<(), String> {
    let server = match server.as_deref().map(str::trim) {
        None | Some("") => None,
        Some(typed) => Some(connection::parse_server(typed)?.to_string()),
    };
    let mut session = session.lock().unwrap();
    let settings = Settings { server, ..session.settings.clone() };
    save(&app, &settings)?;
    if let Some(task) = session.task.take() {
        task.abort();
    }
    session.settings = settings;
    session.phase = Phase::Connecting;
    session.last_page = None;
    session.task = Some(tauri::async_runtime::spawn(establish(app.clone())));
    Ok(())
}

/// Back from the connection page to Sockseek.
#[tauri::command]
fn show_sockseek(app: AppHandle, session: State<Shared>) {
    let page = {
        let session = session.lock().unwrap();
        matches!(session.phase, Phase::Connected).then(|| session.last_page.clone().unwrap_or_else(|| session.settings.url()))
    };
    if let (Some(page), Some(window)) = (page, app.get_webview_window("main")) {
        let _ = window.navigate(page);
    }
}

/// Shows the window on a page of Sockseek.
fn open_page(app: &AppHandle, page: Url) {
    match app.get_webview_window("main") {
        Some(window) => {
            let _ = window.navigate(page);
        }
        None => app.state::<Shared>().lock().unwrap().last_page = Some(page),
    }
    open(app);
}

fn save(app: &AppHandle, settings: &Settings) -> Result<(), String> {
    let directory = app.path().app_config_dir().map_err(|error| error.to_string())?;
    settings.save(&directory).map_err(|error| format!("Cannot save to {}: {error}", directory.display()))
}

fn stop_daemon(session: &Shared) {
    let daemon = session.lock().unwrap().daemon.take();
    if let Some(daemon) = daemon {
        daemon.stop();
    }
}

fn same_origin(a: &Url, b: &Url) -> bool {
    a.scheme() == b.scheme() && a.host() == b.host() && a.port_or_known_default() == b.port_or_known_default()
}

/// The app's own page: progress and errors while connecting, and where to connect
/// when `choose`. It is given Sockseek's colours, to have them from its first paint.
fn own_page_path(settings: &Settings, choose: bool) -> String {
    let [background, text] = [settings.background, settings.text].map(|[r, g, b]| format!("{r},{g},{b}"));
    format!("index.html?background={background}&text={text}{}", if choose { "&choose" } else { "" })
}

fn own_page(settings: &Settings, choose: bool) -> Url {
    let origin = if cfg!(windows) { "http://tauri.localhost/" } else { "tauri://localhost/" };
    Url::parse(origin).and_then(|origin| origin.join(&own_page_path(settings, choose))).expect("the app's own address")
}

fn is_own_page(url: &Url) -> bool {
    url.scheme() == "tauri" || url.host_str() == Some("tauri.localhost")
}

/// Where the window is, to open there again.
fn remember_page(session: &mut Session, window: &tauri::WebviewWindow) {
    let base = session.settings.url();
    session.last_page = window.url().ok().filter(|page| same_origin(page, &base));
}

/// Shows the window: on Sockseek, or on the app's own page while there is none to show.
fn open(app: &AppHandle) {
    if let Some(window) = app.get_webview_window("main") {
        let _ = window.unminimize();
        let _ = window.show();
        let _ = window.set_focus();
        return;
    }
    let (page, [red, green, blue]) = {
        let session = app.state::<Shared>();
        let session = session.lock().unwrap();
        let page = match session.phase {
            Phase::Connected => WebviewUrl::External(session.last_page.clone().unwrap_or_else(|| session.settings.url())),
            _ => WebviewUrl::App(own_page_path(&session.settings, false).into()),
        };
        (page, session.settings.background)
    };
    let (navigating, popup) = (app.clone(), app.clone());
    let built = WebviewWindowBuilder::new(app, "main", page)
        .title("Sockseek")
        .inner_size(1600.0, 960.0)
        .min_inner_size(360.0, 480.0)
        .zoom_hotkeys_enabled(true)
        // What shows before a page has painted.
        .background_color(tauri::window::Color(red, green, blue, 255))
        // The window stays on Sockseek and the app's own page. Anything else is for the browser.
        .on_navigation(move |url| {
            let base = navigating.state::<Shared>().lock().unwrap().settings.url();
            if same_origin(url, &base) || is_own_page(url) || url.scheme() == "about" {
                return true;
            }
            let _ = navigating.opener().open_url(url.as_str(), None::<&str>);
            false
        })
        .on_new_window(move |url, _| {
            let _ = popup.opener().open_url(url.as_str(), None::<&str>);
            NewWindowResponse::Deny
        })
        .build();
    if let Err(error) = built {
        eprintln!("Cannot open the Sockseek window: {error}");
    }
}

/// Reaches the configured Sockseek, then watches it for notifications. A server is
/// retried until it answers, since the network may not be up yet when the app
/// starts with the computer.
async fn establish(app: AppHandle) {
    let client = reqwest::Client::new();
    let (settings, previous) = {
        let session = app.state::<Shared>();
        let mut session = session.lock().unwrap();
        (session.settings.clone(), session.daemon.take())
    };
    let _ = app.emit("status", ());
    if let Some(daemon) = previous {
        // The daemon of the connection this one replaces. It must be gone before another starts.
        let _ = tauri::async_runtime::spawn_blocking(|| daemon.stop()).await;
    }
    let base = settings.url();
    // Once for each time Sockseek is reached: again after the daemon this app runs has stopped by itself.
    loop {
        loop {
            let outcome = if settings.server.is_some() {
                connection::probe(&client, &base).await.map(|_| None)
            } else {
                let bundled = app.path().resource_dir().unwrap_or_default().join("daemon");
                let logs = app.path().app_log_dir().unwrap_or_else(|_| std::env::temp_dir());
                let downloads = app.path().download_dir().unwrap_or_else(|_| std::env::temp_dir());
                connection::start_local(&client, &bundled, &logs, &downloads).await
            };
            match outcome {
                Ok(daemon) => {
                    let session = app.state::<Shared>();
                    let mut session = session.lock().unwrap();
                    session.daemon = daemon;
                    session.phase = Phase::Connected;
                    break;
                }
                Err(error) => fail(&app, error),
            }
            if settings.server.is_none() {
                return;
            }
            tokio::time::sleep(Duration::from_secs(10)).await;
        }
        let reached = Instant::now();
        page::grant(&app, &base);
        // A window that waited on the app's own page now shows Sockseek. One that shows
        // Sockseek already stays where it is: the page reconnects by itself.
        if let Some(window) = app.get_webview_window("main").filter(|window| window.url().is_ok_and(|url| is_own_page(&url))) {
            let _ = window.navigate(base.clone());
        }
        tokio::select! {
            _ = notifications::watch(app.clone(), client.clone(), base.clone()) => {}
            _ = daemon_exit(&app) => {}
        }
        // Started again, unless it keeps stopping: then the reason is shown instead.
        if reached.elapsed() < Duration::from_secs(30) {
            let logs = app.path().app_log_dir().unwrap_or_default();
            return fail(&app, format!("Sockseek stopped unexpectedly.\n{}", connection::daemon_log_tail(&logs)));
        }
    }
}

/// Records why Sockseek cannot be shown, and shows that in place of it.
fn fail(app: &AppHandle, error: String) {
    let page = {
        let session = app.state::<Shared>();
        let mut session = session.lock().unwrap();
        session.phase = Phase::Failed(error);
        own_page(&session.settings, false)
    };
    let _ = app.emit("status", ());
    if let Some(window) = app.get_webview_window("main").filter(|window| !window.url().is_ok_and(|url| is_own_page(&url))) {
        let _ = window.navigate(page);
    }
}

/// Quits. Asks first when that stops transfers: those of the Sockseek this app runs.
pub fn request_quit(app: &AppHandle) {
    use tauri_plugin_dialog::{DialogExt, MessageDialogButtons, MessageDialogKind};
    let activity = {
        let session = app.state::<Shared>();
        let session = session.lock().unwrap();
        session.daemon.as_ref().map(|_| session.activity).unwrap_or_default()
    };
    let count = |count: i64, what: &str| (count > 0).then(|| format!("{count} {what}{}", if count == 1 { "" } else { "s" }));
    let stopped: Vec<_> = [count(activity.downloads, "download"), count(activity.uploads, "upload")].into_iter().flatten().collect();
    if stopped.is_empty() {
        return app.exit(0);
    }
    let mut dialog = app
        .dialog()
        .message(format!("{} will stop until Sockseek is started again.", stopped.join(" and ")))
        .title("Quit Sockseek?")
        .kind(MessageDialogKind::Warning)
        .buttons(MessageDialogButtons::OkCancelCustom("Quit".into(), "Cancel".into()));
    if let Some(window) = app.get_webview_window("main") {
        dialog = dialog.parent(&window);
    }
    let app = app.clone();
    dialog.show(move |quit| {
        if quit {
            app.exit(0);
        }
    });
}

/// Resolves when the daemon this app started ends on its own.
async fn daemon_exit(app: &AppHandle) {
    loop {
        tokio::time::sleep(Duration::from_secs(2)).await;
        let session = app.state::<Shared>();
        let mut session = session.lock().unwrap();
        if session.daemon.as_mut().is_some_and(OwnedDaemon::exited) {
            session.daemon = None;
            return;
        }
    }
}

fn main() {
    let in_tray = std::env::args().any(|argument| argument == IN_TRAY);
    tauri::Builder::default()
        // First, so that a second start only brings the running app forward.
        .plugin(tauri_plugin_single_instance::init(|app, _, _| open(app)))
        .plugin(tauri_plugin_autostart::init(tauri_plugin_autostart::MacosLauncher::LaunchAgent, Some(vec![IN_TRAY])))
        .plugin(tauri_plugin_dialog::init())
        .plugin(tauri_plugin_opener::init())
        .plugin(tauri_plugin_window_state::Builder::default().build())
        .invoke_handler(tauri::generate_handler![status, connect, show_sockseek, page::options, page::set_option, page::choose_connection, page::pick_folder, page::set_appearance, page::show_in_folder, page::show_logs, page::quit])
        .setup(move |app| {
            let settings = Settings::load(&app.path().app_config_dir()?);
            app.manage(Mutex::new(Session { settings, phase: Phase::Connecting, daemon: None, task: None, last_page: None, activity: Default::default() }));
            // First: Sockseek starts while the tray and the window are made.
            let task = tauri::async_runtime::spawn(establish(app.handle().clone()));
            app.state::<Shared>().lock().unwrap().task = Some(task);
            tray::create(app.handle())?;
            if !in_tray {
                open(app.handle());
            }
            Ok(())
        })
        .on_window_event(|window, event| {
            // Closing leaves the app in the tray without a page: remember where it was.
            if let (WindowEvent::CloseRequested { .. }, "main") = (event, window.label()) {
                let app = window.app_handle();
                let session = app.state::<Shared>();
                let mut session = session.lock().unwrap();
                if let Some(window) = app.get_webview_window("main") {
                    remember_page(&mut session, &window);
                }
                // Once: a closed window otherwise looks like a stopped Sockseek.
                if session.settings.close_to_tray && !session.settings.tray_explained {
                    session.settings.tray_explained = true;
                    let _ = save(app, &session.settings);
                    let opener = app.clone();
                    notifications::show(app, "Sockseek is still running", "It keeps running while the window is closed. To stop it, choose Quit in its tray menu, or press Ctrl+Q in its window.", move || open(&opener));
                }
            }
        })
        .build(tauri::generate_context!())
        .expect("Sockseek Desktop could not start")
        .run(|app, event| match event {
            // No window is the tray state, not the end of the app, unless the user has it otherwise.
            RunEvent::ExitRequested { api, code: None, .. } => {
                if app.state::<Shared>().lock().unwrap().settings.close_to_tray {
                    api.prevent_exit();
                }
            }
            RunEvent::Exit => stop_daemon(&app.state::<Shared>()),
            // The Dock icon, clicked while the window is closed.
            #[cfg(target_os = "macos")]
            RunEvent::Reopen { .. } => open(app),
            _ => {}
        });
}
