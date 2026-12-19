# Introduction

Sockseek is a Soulseek client you use in your browser. You can search, download, share your music and chat with other users. It can also do the searching for you: give it a playlist, a CSV file or an artist, and it finds and downloads the files.

![Sockseek's overview page](./screenshots/overview.png)

You can run it in three ways:

| | Runs | You use it |
|---|---|---|
| [On a server](#on-a-server) | Always, on a home server or NAS | In a browser, from any device |
| [On your computer](#on-your-computer) | While you use it | In a browser on that computer |
| [From the command line](#from-the-command-line) | Only while a command runs | In a terminal or script |

All three share the same settings.

## On a server

Install Sockseek with one of these guides. Each one ends with signing in.

- [Docker Compose](./installation/docker.md)
- [NixOS](./installation/nixos.md)
- [Debian and Ubuntu](./installation/debian.md)
- [Release archive](./installation/release-archive.md), then [start the daemon](./using-sockseek/daemon.md#start-the-daemon)

Then:

1. At first, Sockseek only accepts connections from the server itself. To use it from your other devices, set `server-ip` and put it behind HTTPS. See [Web interface access](./reference/daemon-options.md#access).
2. Forward port 49998 to the server, so other users can connect to you. See [ports and connectivity](./using-sockseek/daemon.md#ports-and-connectivity).
3. [Share your music](./using-sockseek/sharing.md).

## On your computer

Install the [desktop app](./installation/desktop.md). It runs Sockseek in its own window and keeps it in the tray.

To use a browser instead:

1. Install the [release archive](./installation/release-archive.md).
2. Run `sockseek daemon --no-auth` in a terminal and leave it open.
3. Open [http://127.0.0.1:5030](http://127.0.0.1:5030).
4. Enter your Soulseek username and password, and choose a download folder, under **System → Settings**. Restart when Sockseek asks you to.

`--no-auth` turns off signing in. That's safe because Sockseek only accepts connections from your own computer unless you change it.

## From the command line

Each command connects to Soulseek, downloads what you asked for, and exits. Nothing keeps running in the background.

1. Install the [release archive](./installation/release-archive.md).
2. Run `sockseek "Artist - Album Title"`.

See [one-shot downloads](./using-sockseek/one-shot.md). The command line can also send downloads to Sockseek on a server: see the [remote CLI](./using-sockseek/daemon.md#remote-cli).

Used Sockseek 3.x? See [coming from 3.x](./using-sockseek/coming-from-v3.md).
