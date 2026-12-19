# Sockseek Desktop

A [Tauri](https://tauri.app) shell around the daemon's own web UI. Its only page of
its own is the one in `ui/`, shown while connecting and to choose a connection.

- `src/main.rs`: the window, the tray and the app's lifetime.
- `src/connection.rs`: which Sockseek to show, starting the bundled daemon, and the app's settings.
- `src/notifications.rs`: native notifications from the daemon's notifications.
- `src/page.rs`: everything a page served by Sockseek may ask of the app. The web UI's
  side is `webui/src/domains/desktop/`.

Run it from source, with the web UI and daemon of this checkout:

```sh
./dev.sh
```

Build the installers for this system, with the daemon inside:

```sh
dotnet msbuild ../build/PublishZip.targets -t:PublishDesktop -p:RID=linux-x64
```

On Linux this needs the WebKitGTK 4.1 and libayatana-appindicator development packages.
