fn main() {
    // Declared so that each can be granted by name: the connection page gets some,
    // the pages a Sockseek server serves get others.
    tauri_build::try_build(tauri_build::Attributes::new().app_manifest(
        tauri_build::AppManifest::new().commands(&["status", "connect", "show_sockseek", "options", "set_option", "choose_connection", "pick_folder", "set_appearance", "show_in_folder", "show_logs", "quit"]),
    ))
    .expect("tauri build");
}
