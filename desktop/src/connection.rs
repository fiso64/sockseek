//! Which Sockseek the app shows: the one on this computer, started here when none
//! is running, or a server the user named.
use serde::{Deserialize, Serialize};
use std::{
    fs,
    path::{Path, PathBuf},
    process::{Child, Command, Stdio},
    time::{Duration, Instant},
};
use tauri::Url;

/// The daemon's default address. A daemon the user already runs there is used as it is.
const LOCAL: &str = "http://127.0.0.1:5030/";

/// What the app keeps for this computer, in `settings.json`. Starting with the
/// computer is not here: the system's login items say that.
#[derive(Clone, Serialize, Deserialize)]
#[serde(default)]
pub struct Settings {
    /// None: Sockseek on this computer.
    pub server: Option<String>,
    /// Closing the window leaves the app in the tray. Otherwise it quits.
    pub close_to_tray: bool,
    /// Whether the user has been told so.
    pub tray_explained: bool,
    pub notify_messages: bool,
    pub notify_mentions: bool,
    pub notify_wishlists: bool,
    /// Downloads that ended, by what was asked for.
    pub notify_songs: bool,
    pub notify_albums: bool,
    pub notify_files: bool,
    pub notify_lists: bool,
    /// The background and text colours of Sockseek as it was last shown, so that the
    /// window has them before Sockseek is there. Sockseek's defaults until then.
    pub background: [u8; 3],
    pub text: [u8; 3],
}

impl Default for Settings {
    fn default() -> Self {
        Self {
            server: None,
            close_to_tray: true,
            tray_explained: false,
            notify_messages: true,
            notify_mentions: true,
            notify_wishlists: true,
            notify_songs: true,
            notify_albums: true,
            notify_files: true,
            notify_lists: true,
            background: [0x0e, 0x0f, 0x10],
            text: [0xeb, 0xeb, 0xea],
        }
    }
}

impl Settings {
    pub fn load(directory: &Path) -> Self {
        fs::read(directory.join("settings.json"))
            .ok()
            .and_then(|bytes| serde_json::from_slice(&bytes).ok())
            .unwrap_or_default()
    }

    pub fn save(&self, directory: &Path) -> std::io::Result<()> {
        fs::create_dir_all(directory)?;
        fs::write(directory.join("settings.json"), serde_json::to_vec_pretty(self).expect("settings"))
    }

    pub fn url(&self) -> Url {
        self.server.as_deref().and_then(|server| parse_server(server).ok()).unwrap_or_else(|| LOCAL.parse().expect("local URL"))
    }
}

/// The address as the user may type it: the scheme is optional, and a path is kept
/// for a server behind a reverse proxy.
pub fn parse_server(typed: &str) -> Result<Url, String> {
    let typed = typed.trim();
    let with_scheme = if typed.contains("://") { typed.to_owned() } else { format!("http://{typed}") };
    let mut url: Url = with_scheme.parse().map_err(|error| format!("\"{typed}\" is not an address: {error}"))?;
    if !matches!(url.scheme(), "http" | "https") || url.host().is_none() {
        return Err(format!("\"{typed}\" is not an http or https address."));
    }
    if !url.path().ends_with('/') {
        url.set_path(&format!("{}/", url.path()));
    }
    url.set_query(None);
    url.set_fragment(None);
    Ok(url)
}

/// Whether a Sockseek daemon answers at `base`. The session endpoint needs no login.
pub async fn probe(client: &reqwest::Client, base: &Url) -> Result<(), String> {
    let url = base.join("api/auth/session").map_err(|error| error.to_string())?;
    let response = client.get(url).timeout(Duration::from_secs(5)).send().await.map_err(|error| format!("{base} did not answer: {}", root_cause(&error)))?;
    let status = response.status();
    let session: serde_json::Value = response.json().await.map_err(|_| format!("{base} answered ({status}), but not as Sockseek."))?;
    if status.is_success() && session.get("authenticationEnabled").is_some() {
        Ok(())
    } else {
        Err(format!("{base} answered ({status}), but not as Sockseek."))
    }
}

fn root_cause(error: &dyn std::error::Error) -> String {
    let mut cause = error;
    while let Some(source) = cause.source() {
        cause = source;
    }
    cause.to_string()
}

/// A daemon this app started. It stops when its standard input closes, so it
/// never outlives the app, even one that crashed.
pub struct OwnedDaemon(Child);

impl OwnedDaemon {
    /// Whether the daemon has ended on its own.
    pub fn exited(&mut self) -> bool {
        !matches!(self.0.try_wait(), Ok(None))
    }

    pub fn stop(mut self) {
        drop(self.0.stdin.take());
        let deadline = Instant::now() + Duration::from_secs(20);
        while Instant::now() < deadline {
            if matches!(self.0.try_wait(), Ok(Some(_)) | Err(_)) {
                return;
            }
            std::thread::sleep(Duration::from_millis(50));
        }
        let _ = self.0.kill();
    }
}

/// Uses the daemon already on this computer, or starts the bundled one from
/// `bundled` and waits until it answers. `downloads` is where a daemon without a
/// download folder saves.
pub async fn start_local(client: &reqwest::Client, bundled: &Path, logs: &Path, downloads: &Path) -> Result<Option<OwnedDaemon>, String> {
    let base: Url = LOCAL.parse().expect("local URL");
    if probe(client, &base).await.is_ok() {
        return Ok(None);
    }
    // SOCKSEEK_DAEMON names another daemon for development.
    // Absolute, since the daemon starts in another directory.
    let program = match std::env::var_os("SOCKSEEK_DAEMON") {
        Some(path) => std::path::absolute(&path).unwrap_or_else(|_| PathBuf::from(path)),
        None => bundled.join(format!("sockseek{}", std::env::consts::EXE_SUFFIX)),
    };
    if !program.is_file() {
        return Err(format!("The Sockseek daemon is missing from {}.", program.display()));
    }
    fs::create_dir_all(logs).map_err(|error| format!("Cannot write logs to {}: {error}", logs.display()))?;
    let log = logs.join("daemon.log");
    // The log of the run before this one says why that one ended.
    let _ = fs::rename(&log, logs.join("daemon.previous.log"));
    let output = fs::File::create(&log).map_err(|error| format!("Cannot write {}: {error}", log.display()))?;
    let mut command = Command::new(&program);
    command
        // Unauthenticated only ever on loopback, whatever the configuration file says.
        .args(["daemon", "--no-auth", "--daemon-ip", "127.0.0.1", "--daemon-port", "5030", "--stop-on-stdin-close"])
        .stdin(Stdio::piped())
        .stdout(output.try_clone().map_err(|error| error.to_string())?)
        .stderr(output);
    if downloads.is_dir() {
        command.current_dir(downloads);
    }
    #[cfg(windows)]
    std::os::windows::process::CommandExt::creation_flags(&mut command, 0x0800_0000); // CREATE_NO_WINDOW
    let mut child = command.spawn().map_err(|error| format!("Cannot start {}: {error}", program.display()))?;

    let deadline = Instant::now() + Duration::from_secs(60);
    loop {
        if probe(client, &base).await.is_ok() {
            return Ok(Some(OwnedDaemon(child)));
        }
        let exited = child.try_wait().ok().flatten();
        if exited.is_some() || Instant::now() > deadline {
            let _ = child.kill();
            let reason = match exited {
                Some(status) => format!("Sockseek stopped while starting ({status})."),
                None => "Sockseek did not start within a minute.".to_owned(),
            };
            return Err(format!("{reason}\n{}", last_lines(&log, 6)));
        }
        tokio::time::sleep(Duration::from_millis(20)).await;
    }
}

/// The end of the log of the daemon this app started, to explain a failure.
pub fn daemon_log_tail(logs: &Path) -> String {
    last_lines(&logs.join("daemon.log"), 6)
}

fn last_lines(log: &Path, count: usize) -> String {
    let text = fs::read_to_string(log).unwrap_or_default();
    let lines: Vec<&str> = text.lines().filter(|line| !line.trim().is_empty()).collect();
    lines[lines.len().saturating_sub(count)..].join("\n")
}
