//! Everything a page served by Sockseek may ask of this app: the desktop options
//! the web UI shows in its settings. The web UI's side is
//! `webui/src/domains/desktop/shell.svelte.ts`.
use crate::Shared;
use serde::Serialize;
use tauri::{AppHandle, Manager, State, Url};
use tauri_plugin_autostart::ManagerExt;
use tauri_plugin_dialog::DialogExt;
use tauri_plugin_opener::OpenerExt;

/// Opens these commands to the pages of the Sockseek at `base`.
/// Nothing else of the app is open to them.
pub fn grant(app: &AppHandle, base: &Url) {
    let capability = serde_json::json!({
        "identifier": "sockseek-page",
        "windows": ["main"],
        "remote": { "urls": [format!("{}/*", base.origin().ascii_serialization())] },
        "permissions": ["allow-options", "allow-set-option", "allow-choose-connection", "allow-pick-folder", "allow-set-appearance", "allow-show-in-folder", "allow-show-logs", "allow-quit"],
    });
    if let Err(error) = app.add_capability(capability.to_string()) {
        eprintln!("The desktop options are unavailable to the page: {error}");
    }
}

/// The app's options on this computer, as the settings show them.
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Options {
    /// The server shown, or none for the Sockseek that runs here.
    server: Option<String>,
    autostart: bool,
    close_to_tray: bool,
    notify_messages: bool,
    notify_mentions: bool,
    notify_wishlists: bool,
    notify_songs: bool,
    notify_albums: bool,
    notify_files: bool,
    notify_lists: bool,
}

#[tauri::command]
pub fn options(app: AppHandle, session: State<Shared>) -> Options {
    let settings = session.lock().unwrap().settings.clone();
    Options {
        server: settings.server,
        autostart: app.autolaunch().is_enabled().unwrap_or(false),
        close_to_tray: settings.close_to_tray,
        notify_messages: settings.notify_messages,
        notify_mentions: settings.notify_mentions,
        notify_wishlists: settings.notify_wishlists,
        notify_songs: settings.notify_songs,
        notify_albums: settings.notify_albums,
        notify_files: settings.notify_files,
        notify_lists: settings.notify_lists,
    }
}

/// Turns one option on or off, by its name in `Options`.
#[tauri::command]
pub fn set_option(app: AppHandle, session: State<Shared>, name: &str, on: bool) -> Result<Options, String> {
    if name == "autostart" {
        let login = app.autolaunch();
        if on { login.enable() } else { login.disable() }.map_err(|error| error.to_string())?;
    } else {
        let mut session = session.lock().unwrap();
        let mut settings = session.settings.clone();
        match name {
            "closeToTray" => settings.close_to_tray = on,
            "notifyMessages" => settings.notify_messages = on,
            "notifyMentions" => settings.notify_mentions = on,
            "notifyWishlists" => settings.notify_wishlists = on,
            "notifySongs" => settings.notify_songs = on,
            "notifyAlbums" => settings.notify_albums = on,
            "notifyFiles" => settings.notify_files = on,
            "notifyLists" => settings.notify_lists = on,
            _ => return Err(format!("There is no option {name}.")),
        }
        crate::save(&app, &settings)?;
        session.settings = settings;
    }
    Ok(options(app, session))
}

/// From Sockseek to the connection page, to show another Sockseek.
#[tauri::command]
pub fn choose_connection(app: AppHandle, session: State<Shared>) {
    let Some(window) = app.get_webview_window("main") else { return };
    let mut session = session.lock().unwrap();
    crate::remember_page(&mut session, &window);
    let _ = window.navigate(crate::own_page(&session.settings, true));
}

/// A folder of this computer, chosen in the system's own dialog. Only for the
/// Sockseek that runs here: a server's folders are not this computer's.
#[tauri::command]
pub async fn pick_folder(app: AppHandle, window: tauri::WebviewWindow, start: Option<String>) -> Result<Option<String>, String> {
    if app.state::<Shared>().lock().unwrap().settings.server.is_some() {
        return Err("Folders are chosen on the computer Sockseek runs on.".into());
    }
    let mut dialog = app.dialog().file().set_parent(&window);
    if let Some(start) = start.filter(|start| std::path::Path::new(start).is_dir()) {
        dialog = dialog.set_directory(start);
    }
    Ok(dialog.blocking_pick_folder().and_then(|folder| folder.into_path().ok()).map(|folder| folder.to_string_lossy().into_owned()))
}

/// Shows a downloaded file in its folder, or opens a downloaded folder, in the system's file
/// manager. Nothing is opened with a program: what a peer sent is not run from here.
#[tauri::command]
pub fn show_in_folder(app: AppHandle, session: State<Shared>, path: &str) -> Result<(), String> {
    if session.lock().unwrap().settings.server.is_some() {
        return Err("The file is on the computer Sockseek runs on.".into());
    }
    let path = std::path::Path::new(path);
    if path.is_dir() {
        app.opener().open_path(path.to_string_lossy(), None::<&str>).map_err(|error| error.to_string())
    } else if path.is_file() {
        app.opener().reveal_item_in_dir(path).map_err(|error| error.to_string())
    } else {
        Err(format!("{} is no longer there.", path.display()))
    }
}

/// Opens the folder with the logs of the app and of the Sockseek it runs.
#[tauri::command]
pub fn show_logs(app: AppHandle) -> Result<(), String> {
    let logs = app.path().app_log_dir().map_err(|error| error.to_string())?;
    std::fs::create_dir_all(&logs).map_err(|error| error.to_string())?;
    app.opener().open_path(logs.to_string_lossy(), None::<&str>).map_err(|error| error.to_string())
}

/// Quits the app, as the tray's Quit does.
#[tauri::command]
pub fn quit(app: AppHandle) {
    crate::request_quit(&app);
}

/// Sockseek's background and text colours as the page shows them, kept for the
/// window to have before Sockseek is there.
#[tauri::command]
pub fn set_appearance(app: AppHandle, session: State<Shared>, background: [u8; 3], text: [u8; 3]) {
    let mut session = session.lock().unwrap();
    if (session.settings.background, session.settings.text) != (background, text) {
        (session.settings.background, session.settings.text) = (background, text);
        let _ = crate::save(&app, &session.settings);
        if let Some(window) = app.get_webview_window("main") {
            let _ = window.set_background_color(Some(tauri::window::Color(background[0], background[1], background[2], 255)));
        }
    }
}
