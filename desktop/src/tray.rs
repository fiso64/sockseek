//! The tray icon the app lives in while its window is closed. A click shows the
//! window, or closes it when it is already in front; the menu is the system's
//! usual one for a tray icon.
use tauri::{AppHandle, Manager};

/// What a click on the icon does.
fn toggle(app: &AppHandle) {
    match app.get_webview_window("main").filter(|window| window.is_focused().unwrap_or(false)) {
        Some(window) => {
            let _ = window.close();
        }
        None => crate::open(app),
    }
}

/// Linux: a StatusNotifierItem. Tauri's tray goes through libappindicator there,
/// which opens the menu on every click and reports none of them.
#[cfg(target_os = "linux")]
mod linux {
    use ksni::menu::{MenuItem, StandardItem};
    use tauri::AppHandle;

    pub struct Icon {
        pub app: AppHandle,
        pub picture: ksni::Icon,
        /// What the pointer over the icon is told.
        pub status: String,
    }

    impl Icon {
        fn item(label: &str, action: fn(&AppHandle)) -> MenuItem<Self> {
            StandardItem {
                label: label.into(),
                activate: Box::new(move |icon: &mut Self| {
                    let app = icon.app.clone();
                    let _ = icon.app.run_on_main_thread(move || action(&app));
                }),
                ..Default::default()
            }
            .into()
        }
    }

    impl ksni::Tray for Icon {
        fn id(&self) -> String {
            "sockseek-desktop".into()
        }
        fn title(&self) -> String {
            "Sockseek".into()
        }
        fn tool_tip(&self) -> ksni::ToolTip {
            ksni::ToolTip { title: "Sockseek".into(), description: self.status.clone(), ..Default::default() }
        }
        fn icon_pixmap(&self) -> Vec<ksni::Icon> {
            vec![self.picture.clone()]
        }
        fn activate(&mut self, _x: i32, _y: i32) {
            let app = self.app.clone();
            let _ = self.app.run_on_main_thread(move || super::toggle(&app));
        }
        fn menu(&self) -> Vec<MenuItem<Self>> {
            vec![Self::item("Open Sockseek", crate::open), MenuItem::Separator, Self::item("Quit", crate::request_quit)]
        }
    }
}

#[cfg(target_os = "linux")]
pub fn create(app: &AppHandle) -> tauri::Result<()> {
    use ksni::blocking::TrayMethods;

    let image = app.default_window_icon().expect("application icon");
    // The protocol takes ARGB, the image is RGBA.
    let data = image.rgba().chunks_exact(4).flat_map(|pixel| [pixel[3], pixel[0], pixel[1], pixel[2]]).collect();
    let picture = ksni::Icon { width: image.width() as i32, height: image.height() as i32, data };
    // A desktop without a tray is not an error: the app is then reached by starting it again.
    match (linux::Icon { app: app.clone(), picture, status: String::new() }).spawn() {
        Ok(handle) => {
            app.manage(handle);
        }
        Err(error) => eprintln!("No tray icon: {error}"),
    }
    Ok(())
}

/// What the pointer over the icon is told below the app's name: the connection and the transfers.
#[cfg(target_os = "linux")]
pub fn set_status(app: &AppHandle, status: &str) {
    if let Some(handle) = app.try_state::<ksni::blocking::Handle<linux::Icon>>() {
        // The handle blocks, which the caller's thread may not.
        let (handle, status) = (handle.inner().clone(), status.to_owned());
        std::thread::spawn(move || handle.update(|icon| icon.status = status));
    }
}

#[cfg(not(target_os = "linux"))]
pub fn set_status(app: &AppHandle, status: &str) {
    if let Some(tray) = app.tray_by_id("sockseek") {
        let _ = tray.set_tooltip(Some(format!("Sockseek\n{status}")));
    }
}

#[cfg(not(target_os = "linux"))]
pub fn create(app: &AppHandle) -> tauri::Result<()> {
    use tauri::menu::{Menu, MenuItem, PredefinedMenuItem};
    use tauri::tray::{MouseButton, MouseButtonState, TrayIconBuilder, TrayIconEvent};

    let menu = Menu::with_items(
        app,
        &[
            &MenuItem::with_id(app, "open", "Open Sockseek", true, None::<&str>)?,
            &PredefinedMenuItem::separator(app)?,
            &MenuItem::with_id(app, "quit", "Quit", true, None::<&str>)?,
        ],
    )?;
    TrayIconBuilder::with_id("sockseek")
        .icon(app.default_window_icon().expect("application icon").clone())
        .tooltip("Sockseek")
        .menu(&menu)
        .show_menu_on_left_click(false)
        .on_menu_event(|app, event| match event.id.as_ref() {
            "open" => crate::open(app),
            "quit" => crate::request_quit(app),
            _ => {}
        })
        .on_tray_icon_event(|tray, event| {
            if let TrayIconEvent::Click { button: MouseButton::Left, button_state: MouseButtonState::Up, .. } = event {
                toggle(tray.app_handle());
            }
        })
        .build(app)?;
    Ok(())
}
