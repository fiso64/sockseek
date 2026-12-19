//! What the app tells the user about Sockseek while its window is not in front: native
//! notifications for private messages, room mentions, wishlist items that were found or
//! downloaded and downloads that ended, and the tray's line about transfers. The daemon
//! decides what is news. Clicking a notification opens the window on what it is about.
use serde::{de::DeserializeOwned, Deserialize};
use std::collections::{HashMap, HashSet};
use std::time::Duration;
use tauri::{AppHandle, Manager, Url};

#[derive(Deserialize)]
struct Page {
    items: Vec<Notification>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Notification {
    sequence: i64,
    kind: String,
    actor: String,
    target_name: String,
    preview: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Wishlist {
    wishlist_id: String,
    settings: WishlistSettings,
    new_count: i64,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct WishlistSettings {
    name: String,
    on_found: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct WishlistItem {
    item_id: String,
    has_news: bool,
    title: Option<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Snapshot {
    daemon: Option<Daemon>,
    activity_summary: Activity,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Daemon {
    soulseek_client: SoulseekClient,
}

#[derive(Deserialize)]
struct SoulseekClient {
    flags: Vec<String>,
}

/// The transfers that are not finished, and their speed in bytes a second.
#[derive(Deserialize, Default, Clone, Copy, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct Activity {
    pub downloads: i64,
    pub uploads: i64,
    download_rate: i64,
    upload_rate: i64,
}

#[derive(Deserialize)]
struct Jobs {
    items: Vec<Job>,
}

#[derive(Deserialize)]
struct JobDetail {
    summary: Job,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Job {
    job_id: String,
    display: JobDisplay,
    lifecycle: JobLifecycle,
    relationships: JobRelationships,
    stats: Option<JobStats>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct JobDisplay {
    display_id: i64,
    kind: String,
    item_name: Option<String>,
    query_text: Option<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct JobLifecycle {
    lifecycle_state: String,
    terminal_outcome: String,
    failure_message: Option<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct JobRelationships {
    result_job_id: Option<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct JobStats {
    member_count: Option<i64>,
    downloaded_member_count: Option<i64>,
}

/// Downloads as last read: the newest one's number, and those that had not ended.
#[derive(Default)]
struct Downloads {
    newest: i64,
    running: HashSet<String>,
}

/// A wishlist's news as last read: how much, and for which items.
type WishlistNews = HashMap<String, (i64, HashSet<String>)>;

pub async fn watch(app: AppHandle, client: reqwest::Client, base: Url) {
    // A server with a login is read with the window's session. It is kept after the
    // window closes, and is gone once the app restarts into the tray.
    let mut session = String::new();
    // What was news before the app started is not announced: none of these until read once.
    let mut shown_through: Option<i64> = None;
    let mut wishlists: Option<WishlistNews> = None;
    let mut downloads: Option<Downloads> = None;
    let mut told = (String::new(), 0);
    let mut unread = 0;
    for look in 0u64.. {
        tokio::time::sleep(Duration::from_secs(2)).await;
        let window = app.get_webview_window("main");
        if let Some(cookies) = window.as_ref().and_then(|window| window.cookies_for_url(base.clone()).ok()) {
            session = cookies.iter().map(|cookie| format!("{}={}", cookie.name(), cookie.value())).collect::<Vec<_>>().join("; ");
        }
        let server = Server { client: &client, base: &base, session: &session };
        // News can wait a few seconds. What the tray says about speed should not be that old.
        if look % 3 == 0 {
            let quiet = window.is_some_and(|window| window.is_focused().unwrap_or(false));
            let settings = app.state::<crate::Shared>().lock().unwrap().settings.clone();
            unread = chat(&app, &server, &settings, quiet, &mut shown_through).await + wishlist_news(&app, &server, &settings, quiet, &mut wishlists).await;
            ended_downloads(&app, &server, &settings, quiet, &mut downloads).await;
        }
        let snapshot = server.read::<Snapshot>("api/daemon/snapshot?detail=Overview").await;
        let activity = snapshot.as_ref().map(|snapshot| snapshot.activity_summary).unwrap_or_default();
        app.state::<crate::Shared>().lock().unwrap().activity = activity;
        // The tray and the taskbar say what the closed window cannot.
        let now = (status(snapshot.as_ref()), unread);
        if now != told {
            crate::tray::set_status(&app, &now.0);
            if let Some(window) = app.get_webview_window("main") {
                let _ = window.set_badge_count(Some(now.1).filter(|count| *count > 0));
            }
            told = now;
        }
    }
}

/// For the tray, always in the same shape: the connection to Soulseek as Sockseek's own
/// pages name it, then downloads and uploads with their speed.
fn status(snapshot: Option<&Snapshot>) -> String {
    let Some(snapshot) = snapshot else { return "Sockseek is not reachable".to_owned() };
    let steps = [("LoggedIn", "Logged in"), ("LoggingIn", "Logging in"), ("Disconnecting", "Disconnecting"), ("Connected", "Connected"), ("Connecting", "Connecting")];
    let flags = snapshot.daemon.as_ref().map(|daemon| daemon.soulseek_client.flags.as_slice()).unwrap_or_default();
    let soulseek = steps.iter().find(|(flag, _)| flags.iter().any(|set| set == flag)).map_or("Disconnected", |(_, label)| label);
    let activity = snapshot.activity_summary;
    format!("Soulseek: {soulseek}\n↓ {} · {}\n↑ {} · {}", activity.downloads, speed(activity.download_rate), activity.uploads, speed(activity.upload_rate))
}

struct Server<'a> {
    client: &'a reqwest::Client,
    base: &'a Url,
    session: &'a str,
}

impl Server<'_> {
    fn page(&self, path: &str) -> Url {
        self.base.join(path).unwrap_or_else(|_| self.base.clone())
    }

    async fn read<T: DeserializeOwned>(&self, path: &str) -> Option<T> {
        let mut request = self.client.get(self.page(path)).timeout(Duration::from_secs(10));
        if !self.session.is_empty() {
            request = request.header("Cookie", self.session);
        }
        let response = request.send().await.ok()?;
        if !response.status().is_success() {
            return None;
        }
        response.json().await.ok()
    }
}

fn speed(bytes: i64) -> String {
    match bytes {
        ..1_000 => format!("{bytes} B/s"),
        ..1_000_000 => format!("{} kB/s", bytes / 1_000),
        _ => format!("{:.1} MB/s", bytes as f64 / 1e6),
    }
}

/// Returns how many chat notifications are unread.
async fn chat(app: &AppHandle, server: &Server<'_>, settings: &crate::connection::Settings, quiet: bool, shown_through: &mut Option<i64>) -> i64 {
    let Some(mut page) = server.read::<Page>("api/notifications?unread=true&limit=20").await else { return 0 };
    let newest = page.items.iter().map(|item| item.sequence).max();
    if let Some(through) = *shown_through {
        page.items.sort_by_key(|item| item.sequence);
        let wanted = |item: &Notification| if item.kind == "RoomMention" { settings.notify_mentions } else { settings.notify_messages };
        for item in page.items.iter().filter(|item| item.sequence > through && !quiet && wanted(item)) {
            let title = if item.kind == "RoomMention" { format!("{} in {}", item.actor, item.target_name) } else { item.actor.clone() };
            // Rooms have no address of their own in the web UI.
            let chat = if item.kind == "RoomMention" { "chat".to_owned() } else { format!("chat/users/{}", encode(&item.actor)) };
            let (opener, page) = (app.clone(), server.page(&chat));
            show(app, &title, &item.preview, move || crate::open_page(&opener, page));
        }
    }
    *shown_through = Some(newest.unwrap_or(0).max(shown_through.unwrap_or(0)));
    page.items.len() as i64
}

/// A wishlist's news is what it found, or what it downloaded, by what it does with a find.
/// Returns how much news there is.
async fn wishlist_news(app: &AppHandle, server: &Server<'_>, settings: &crate::connection::Settings, quiet: bool, known: &mut Option<WishlistNews>) -> i64 {
    let Some(lists) = server.read::<Vec<Wishlist>>("api/wishlists").await else { return 0 };
    let total = lists.iter().map(|list| list.new_count).sum();
    let (first, news) = (known.is_none(), known.get_or_insert_with(HashMap::new));
    news.retain(|id, _| lists.iter().any(|list| &list.wishlist_id == id));
    for list in lists {
        let before = news.get(&list.wishlist_id);
        let had = before.map_or(0, |(count, _)| *count);
        if before.is_some() && had == list.new_count {
            continue;
        }
        // Items are read only when the count moved: a wishlist nobody looked at is not read again and again.
        let items = if list.new_count == 0 {
            Vec::new()
        } else {
            let Some(items) = server.read::<Vec<WishlistItem>>(&format!("api/wishlists/{}/items", list.wishlist_id)).await else { continue };
            items.into_iter().filter(|item| item.has_news).collect()
        };
        let risen = list.new_count - had;
        if !first && risen > 0 && !quiet && settings.notify_wishlists {
            let fresh: Vec<_> = items.iter().filter(|item| before.is_none_or(|(_, ids)| !ids.contains(&item.item_id))).collect();
            let downloads = list.settings.on_found == "Download";
            let body = match (risen, fresh.as_slice()) {
                (1, [WishlistItem { title: Some(title), .. }]) => format!("{}: {title}", if downloads { "Downloaded" } else { "Found" }),
                (1, _) => format!("1 item {}", if downloads { "downloaded" } else { "found" }),
                _ => format!("{risen} items {}", if downloads { "downloaded" } else { "found" }),
            };
            let (opener, page) = (app.clone(), server.page(&format!("wishlists/{}", list.wishlist_id)));
            show(app, &list.settings.name, &body, move || crate::open_page(&opener, page));
        }
        news.insert(list.wishlist_id, (list.new_count, items.into_iter().map(|item| item.item_id).collect()));
    }
    total
}

/// Downloads as the Downloads page lists them: what the user asked for, not the songs of
/// an album or a list one by one. One that ended since the last look is announced.
async fn ended_downloads(app: &AppHandle, server: &Server<'_>, settings: &crate::connection::Settings, quiet: bool, known: &mut Option<Downloads>) {
    let newest = "api/jobs?newestFirst=true&limit=50&excludeExtractResults=true&excludeKinds=Search&excludeKinds=RetrieveFolder";
    let Some(page) = server.read::<Jobs>(newest).await else { return };
    let (first, downloads) = (known.is_none(), known.get_or_insert_with(Downloads::default));
    let mut jobs = page.items;
    // Those no longer among the newest, and the lists that imports made, are read one by one.
    for id in downloads.running.clone() {
        if !jobs.iter().any(|job| job.job_id == id) {
            match server.read::<JobDetail>(&format!("api/jobs/{id}")).await {
                Some(detail) => jobs.push(detail.summary),
                None => {
                    downloads.running.remove(&id);
                }
            }
        }
    }
    let seen = downloads.newest;
    for job in jobs {
        downloads.newest = downloads.newest.max(job.display.display_id);
        if job.lifecycle.lifecycle_state != "Terminal" {
            downloads.running.insert(job.job_id);
            continue;
        }
        // Ended while watched, or started and ended between two looks.
        let news = downloads.running.remove(&job.job_id) || job.display.display_id > seen;
        if first || !news {
            continue;
        }
        // An import ends when its list is read. The list it made is the download.
        if let ("Extract", "Succeeded", Some(list)) = (job.display.kind.as_str(), job.lifecycle.terminal_outcome.as_str(), &job.relationships.result_job_id) {
            downloads.running.insert(list.clone());
            continue;
        }
        let wanted = match job.display.kind.as_str() {
            "Song" => settings.notify_songs,
            "Album" => settings.notify_albums,
            "RemoteFile" | "RemoteDirectory" | "Generic" => settings.notify_files,
            _ => settings.notify_lists,
        };
        let counts = job.stats.as_ref().and_then(|stats| Some((stats.downloaded_member_count?, stats.member_count?))).filter(|(_, members)| *members > 1);
        let body = match (job.lifecycle.terminal_outcome.as_str(), counts) {
            ("Succeeded" | "PartialSuccess", Some((downloaded, members))) => format!("{downloaded} of {members} downloaded"),
            ("Succeeded", None) => "Downloaded".to_owned(),
            ("PartialSuccess", None) => "Downloaded in part".to_owned(),
            ("Failed", _) => job.lifecycle.failure_message.map_or("Failed".to_owned(), |message| format!("Failed: {message}")),
            // Skipped and cancelled downloads are no news to who skipped or cancelled them.
            _ => continue,
        };
        if wanted && !quiet {
            let title = job.display.item_name.or(job.display.query_text).unwrap_or_else(|| "Download".to_owned());
            let (opener, page) = (app.clone(), server.page(&format!("jobs/{}", job.job_id)));
            show(app, &title, &body, move || crate::open_page(&opener, page));
        }
    }
}

/// One path segment, percent-encoded.
fn encode(segment: &str) -> String {
    let mut url = Url::parse("http://sockseek/").expect("URL");
    url.path_segments_mut().expect("path").push(segment);
    url.path()[1..].to_owned()
}

/// Shows a notification. `clicked` runs when the user clicks it, where the system
/// reports that: macOS does not through this path.
pub fn show(app: &AppHandle, title: &str, body: &str, clicked: impl FnOnce() + Send + 'static) {
    let (main_thread, clicked) = (app.clone(), std::sync::Mutex::new(Some(clicked)));
    let clicked = move || {
        if let Some(clicked) = clicked.lock().unwrap().take() {
            let _ = main_thread.run_on_main_thread(clicked);
        }
    };
    #[cfg(windows)]
    {
        use tauri_winrt_notification::Toast;
        // An installed app is known to Windows by its identifier. A development build is not.
        let id = if cfg!(debug_assertions) { Toast::POWERSHELL_APP_ID } else { app.config().identifier.as_str() };
        let _ = Toast::new(id).title(title).text1(body).on_activated(move |_| { clicked(); Ok(()) }).show();
    }
    #[cfg(not(windows))]
    {
        let mut notification = notify_rust::Notification::new();
        notification.appname("Sockseek").summary(title);
        #[cfg(target_os = "macos")]
        {
            let _ = notify_rust::set_application(&app.config().identifier);
            let _ = notification.body(body).show();
            let _ = clicked;
        }
        #[cfg(not(target_os = "macos"))]
        {
            // The body is markup here, and its text comes from other people.
            let text = body.replace('&', "&amp;").replace('<', "&lt;").replace('>', "&gt;");
            notification.body(&text).icon("sockseek-desktop").action("default", "Open");
            if let Ok(shown) = notification.show() {
                // Until it is clicked or goes away.
                std::thread::spawn(move || shown.wait_for_action(|action| if action == "default" { clicked() }));
            }
        }
    }
}
