# Coming from 3.x

Sockseek 3.x was a command-line downloader. 4.0 keeps that tool and adds a daemon that is a full Soulseek client, with a web interface, file sharing and chat.

## One-shot downloads still work

You do not need the daemon. `sockseek "Artist - Album Title" -t` and every other [one-shot download](./one-shot.md) runs as it did in 3.x: it connects to Soulseek, downloads, and exits.

Your config file is read from the same place, and inputs, file conditions, name formats, profiles and on-complete actions keep their meaning. At most you will need the small config changes below.

## Update your config and scripts

"Aggregate" mode is now called "Groups". The short flag `-g` is unchanged. The following options have been renamed:

| 3.x | 4.0 |
|---|---|
| `--aggregate` | `--group` |
| `--aggregate-length-tol` | `--group-length-tol` |
| `--min-shares-aggregate` | `--min-group-shares` |
| `--input-type soulseek` | `--input-type soulseek-link` |
| `--mock-files-no-read-tags` | `--no-mock-files-read-tags` |
| `--yt-dlp` | `--yt-dlp-fallback` |

Some short names are gone, such as `--np` and `--nbf`. Use the full name, such as `--no-progress` or `--no-browse-folder`.

These options no longer exist:

- **`--extract-max-track-count`**: this is now the default; see below.
- **`--concurrent-jobs`**: Use `--concurrent-searches` to pace a large download.
- **`--shared-files` and `--shared-folders`**: they only set the numbers reported to the Soulseek server. The daemon now [shares real folders](./daemon.md) and reports their actual counts.
- **`--skip-mode-output-dir` and `--skip-mode-music-dir`**: inputs that keep an index skip what it records unless `--no-skip-existing` is set. To match files in the download folder by name or tag, list it with `--skip-music-dir`, which now takes several folders, and choose the match with `--skip-match name|tag`.
- **`--skip-check-cond` and `--skip-check-pref-cond`**: use `--skip-check required` or `--skip-check preferred`.
- **`--album-art` and `--album-art-only`**: albums are downloaded with the images in their folder.

Downloads no longer open a Spotify login in the browser, and `--spotify-token` is gone. Log in once with `sockseek spotify-login` and set `spotify-refresh` to the token it prints. See [setting up Spotify](../downloading/auto-downloads.md#setting-up-spotify).

## Changed defaults

- **Album track counts from the source are enforced.** When a source such as Spotify or MusicBrainz says how many tracks an album has, a folder must have exactly that many audio files to match. In 3.x only the minimum was applied unless you opted in. Turn either limit off with `--no-extract-min-tracks` or `--no-extract-max-tracks`.
- **No format or quality is preferred by default.** 3.x preferred MP3 files between 200 and 2500 kbps, up to 48 kHz. 4.0 has none of these preferences, so the same search can pick a different file. To get the old ranking back, add this to your config:

  ```ini
  pref-format = mp3
  pref-min-bitrate = 200
  pref-max-bitrate = 2500
  pref-max-samplerate = 48000
  ```
- **Peers get one more chance before being skipped.** A peer's files are downranked after 2 failed downloads and ignored after 3 (`--fails-to-downrank`, `--fails-to-ignore`). In 3.x it was 1 and 2.

## The daemon

3.x had a daemon that only served the remote CLI. In 4.0 it is the Soulseek client, and it is no longer open by default.

- **It requires sign-in.** Set a web interface password before starting it, or run it with `--no-auth` on a computer only you can reach. See [daemon and remote access](./daemon.md).
- **The remote CLI needs an API key**, passed with `--remote-api-key` or `--remote-api-key-file`, unless the daemon runs with `--no-auth`.
- **Everything the download tool does is in the interface** under **Automatic download**, so a playlist or CSV download no longer needs a terminal.

## Found something else?

If a 3.x command or config no longer does what it did and this page does not say why, please [open an issue](https://github.com/fiso64/sockseek/issues).
