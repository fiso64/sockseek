# Desktop app

Sockseek Desktop runs Sockseek in its own window, with a tray icon and notifications. Sockseek itself is included.

Download the installer for your system from the [releases](https://github.com/fiso64/sockseek/releases): the `.exe` for Windows, the `.dmg` for macOS, the `.deb` for Debian and Ubuntu, or the `.rpm` for Fedora.

## Good to know

- **Closing the window** — Sockseek keeps running in the tray. Starting the app again brings the window back.
- **GNOME** — Tray icons need the [AppIndicator extension](https://extensions.gnome.org/extension/615/appindicator-support/).
- **Downloads** — They are saved in your Downloads folder until you choose another.
- **Another Soulseek client** — Soulseek allows one connection per account. Use a separate account to keep both connected.
- **Incoming connections** — See [ports and connectivity](../using-sockseek/daemon.md#ports-and-connectivity) to let Soulseek peers reach you.
- **Other devices** — The app's Sockseek accepts connections from this computer only, without signing in. To reach it from other devices, [run the daemon](../using-sockseek/daemon.md#start-the-daemon) yourself instead.
- **Desktop settings** — Starting with the computer, notifications and the connection belong to this computer. They are not part of Sockseek's configuration.

## With a Sockseek server

The app can show a Sockseek that runs elsewhere, such as a home server: under **System → Settings → Desktop**, change the **Connection**. Its files are then on the server, so the app offers no folder dialogs or **Show in folder**.

If the server asks you to sign in, notifications start once you have opened the window.

## With the command line

The app uses the same [config file](../using-sockseek/configuration.md) and data as the `sockseek` command.

If a daemon is already running at `127.0.0.1:5030`, the app shows that one and does not start its own. Quitting the app then leaves it running.
