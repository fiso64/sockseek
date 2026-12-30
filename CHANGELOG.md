<!--
Only list what users truly care about: new features, changes they will notice, and fixes for problems
they may have run into. Leave out small UI tweaks, edge cases and internals. Keep entries short.
Changes to behavior that was intentional go under Changed, not Fixed.
Write options as `option-name`, and as `--option-name` only for what is specific to the command line.
Don't use bold text unless it's something big.
-->

# Changelog

Notable changes in each Sockseek release. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/). Versions loosely follow [Semantic Versioning](https://semver.org/): settings and command-line options can be renamed or removed in a minor version. The [stable API](https://fiso64.github.io/sockseek/reference/api#stability) only has breaking changes in a major version.

## [Unreleased]

### Added

- API keys can be limited by scope (manual search and download only, all downloads and library, chat, Lidarr, full access). Existing keys keep full access. See [key scopes](https://fiso64.github.io/sockseek/reference/api#key-scopes).

### Fixed

- A `regex` that takes very long on a name now fails that download, instead of holding up all others.
- Light mode is more readable.
- Various UI fixes.

## [4.1.0] - 2026-12-29

Before updating, remove `skip-music-dir` and `skip-match` from your config file if you use them, or Sockseek won't start. See Removed below.

### Security

- Album downloads can no longer save files outside your download folder. In all earlier versions, another user could cause this with crafted file names.
- File names, tags and video titles can no longer add arguments to yt-dlp (`yt-dlp-fallback`) or `on-complete` commands. If you use variables inside a shell script, see [File names from other users](https://fiso64.github.io/sockseek/downloading/on-complete#file-names-from-other-users).
- Crafted files and file names can no longer crash or hang Sockseek.
- With `no-auth`, Sockseek now only answers to IP addresses, local names and names in the new `allowed-hosts` option, to prevent DNS rebinding. If you use your own domain, add it there.
- `yt-dlp` and `on-complete` programs are now only looked up in `PATH`, not in the current folder. Use full paths for your own scripts.

### Added

- Release types for artist downloads. Choose which of an artist's releases to download, such as albums, EPs, singles, remixes or live (`release-types`), and whether to include songs found only on other artists' releases (`song-appearances`).
- The individual songs and albums inside a wishlisted playlist or artist can now be edited, for example to correct a title.
- Minimum and maximum song length conditions and ranking preferences (previously, only a single value and tolerance).

### Changed

- Artist downloads are now sorted newest first instead of best known first. With an item limit, you get the newest releases.
- Album downloads use much less memory, because Sockseek rarely needs a peer's whole share list anymore. With @danielfaktor in #235, fixes #234.
- Long playlists and large download queues use much less memory, because search results are no longer kept after a download ends. #240
- Reduce CPU use while downloading and when idle.
- Share rescans are much faster on network drives.
- Turning off `browse-folder` now also applies when a maximum track count is set.
- Shared files you edited since the last rescan are now uploaded instead of refused.
- The Settings page no longer has options that only make sense for one kind of input: `playlist-path`, `parse-title`, `extract-artist`, `artist-maybe-wrong`, `upgrade-to-album` and `deleted-only`. If you set one there, add it to your config file instead, for example in a profile.

### Fixed

- Fix Bandcamp artist URLs failing.
- Fix `--input-type soulseek-link` crashing.
- Fix "New releases only" downloading an artist's old releases when they are added to the search index later.
- Fix "New releases only" never downloading a release that was already announced when you added the artist.
- Fix downloads getting stuck at 100% CPU while checking for albums you already have. #238
- Fix `write-playlist` creating a second playlist named after the input file or link.
- Fix the search results filter not finding files that were added by retrieving a full folder.
- Fix filtering search results showing nothing after changing the view with "View as".
- Fix a NAS's recycle bin, snapshots and thumbnails (`#recycle`, `#snapshot`, `@eaDir`) being shared, and on Windows, files and folders starting with a dot.
- Fix wishlists skipping downloaded items when `skip-existing` is off.
- Various small fixes to wishlists and the web interface.
- Requests for files you don't share no longer slow down large shares.
- Names and messages from other users can no longer add lines to the log or change terminal output.

### Removed

- `skip-music-dir` and `skip-match`. They were made for one-shot downloads and had to scan your whole music folder to see what you already have. On a server that checks wishlists all day, scans of a large library piled up and blocked downloads (#239), and there is no good fix for that yet. Keeping them only for one-shot downloads would have made the command line and the server skip different things.
  - Downloads recorded by the server or in an index file are still skipped. Music you got elsewhere is no longer recognized.
  - Remove both options from your config file before updating, or Sockseek won't start. If you set them in the web interface, Sockseek starts without them, and wishlists may download music you already have in those folders.


## [4.0.0] - 2026-12-22

Sockseek 4.0 turns the daemon into a full Soulseek client with a web interface! One-shot downloads from the CLI work as before. For config and script changes, see [Coming from 3.x](https://fiso64.github.io/sockseek/using-sockseek/coming-from-v3). 

The docs now live at https://fiso64.github.io/sockseek/.

### Added

- **Web interface.** Use Sockseek in the browser. Every download-tool job, including albums, playlists, CSV and list files, is available under **Automatic download**. Web interface can be secured behind a login screen.
- **Everything you expect from a Soulseek client:**
  - **Search.** Search for files, and filter and sort the results as they come in.
  - **Downloads.** Download files or whole folders, follow their progress, and cancel or retry them.
  - **Sharing and uploads.** Share your folders, limit upload slots and speed, and block users or IP addresses.
  - **Browse users.** Browse a peer's shared folders, filter them, and download folders or files from the tree.
  - **Chat.** Private messages and chat rooms, with message history.
- **Search modes.** Besides files, search for tracks and albums, with ranking conditions you can adjust for each search. Group modes combine copies of the same album or song, so an artist search reads like a discography.
- **Search completions.** The search bar suggests songs, albums and artists as you type. The suggestions come from an index stored on your server, so what you type stays private.
- **Artist downloads.** Download an artist's albums, or all their songs.
- **Wishlists.** Built-in wishlists can search (and optionally automatically download) tracks, albums, as well as follow artists and sync playlists.
- **Settings in the browser.** Search and change almost every setting without editing a config file. Most changes apply without a restart.
- **Install options.** An apt repository for Debian and Ubuntu, a NixOS module, and a Docker image.
- **Stable API.** Other programs can use the daemon to search, download and follow transfers. From 4.0 on, stable endpoints stay compatible within a major version; anything marked experimental may still change. See the [API reference](https://fiso64.github.io/sockseek/reference/api).
- **Lidarr (experimental).** Sockseek can be an indexer and download client for Lidarr, and keeps searching for the albums Lidarr is missing.

### Changed

- Album and song searches now return more results.
- Album and song ranking is significantly better at picking the right folder or file.
- "Aggregate" mode is now "Groups": `--aggregate` is `--group`, `--aggregate-length-tol` is `--group-length-tol`, and `--min-shares-aggregate` is `--min-group-shares`. The short flag `-g` is unchanged.
- `--input-type soulseek` is now `--input-type soulseek-link`.
- `--yt-dlp` is now `--yt-dlp-fallback`, and `--mock-files-no-read-tags` is `--no-mock-files-read-tags`.
- **Album track counts from the source are enforced.** A folder must have exactly as many audio files as the source lists. Turn either limit off with `--no-extract-min-tracks` or `--no-extract-max-tracks`.
- **No format or quality is preferred by default.** 3.x preferred MP3 files between 200 and 2500 kbps, up to 48 kHz.
- Peers are downranked after 2 failed downloads and ignored after 3, instead of 1 and 2.
- **The daemon requires sign-in.** The remote CLI needs an API key, unless the daemon runs with `--no-auth`.
- Many ranking and other changes I honestly forgot. Who cares? It's better.

### Removed

- `--extract-max-track-count`, which is now the default.
- `--concurrent-jobs`. Use `--concurrent-searches` to pace a large download.
- `--shared-files` and `--shared-folders`. The daemon reports the counts of the folders it actually shares.
- `--skip-mode-output-dir` and `--skip-mode-music-dir`. Use `--skip-music-dir` with `--skip-match name|tag`.
- `--skip-check-cond` and `--skip-check-pref-cond`. Use `--skip-check required` or `--skip-check preferred`.
- `--album-art` and `--album-art-only`. Albums are downloaded with the images in their folder.
- `--spotify-token`, and the Spotify login during a download. Log in once with `sockseek spotify-login`.
- Some short option names, such as `--np` and `--nbf`. Use the full name.

## [3.1.0] - 2026-11-19

### Added

- Add SoundCloud track and public or private playlist URLs as inputs. Pass a SoundCloud OAuth token with `--soundcloud-token`. By @fain182 in #219.
- Now retries multi-artist searches (i.e. artist parts containing `;`) with each individual artist when no matches are found. Strict artist matching now accepts any listed artist. #220
- Add `--detach` for remote CLI to submit a remote job, print its workflow ID, and exit without waiting. By @hunortakacs in #218.

### Changed

- **Disable required track-length matching by default**. Length still affects ranking. Use `--length-tol 3` to restore the previous three-second limit.
- List files now use two or more spaces or a tab between fields, so double quotes are no longer strictly necessary for inputs containing spaces (as long as they're not consecutive).
- Rework `--desperate` mode into `--fallback-level` (and `--max-fallback-attempts`). `--desperate` is equivalent to fallback level 4.

### Fixed

- Fix remote profiles with a preconfigured input failing when called without an explicit input.
- Fix `--album-art-only` so it ignores audio filters regardless of option order.
- Fix the daemon exhausting Linux file watches when started from a directory with many files. By @hunortakacs in #217.

[Unreleased]: https://github.com/fiso64/sockseek/compare/v4.1.0...HEAD
[4.1.0]: https://github.com/fiso64/sockseek/releases/tag/v4.1.0
[4.0.0]: https://github.com/fiso64/sockseek/releases/tag/v4.0.0
[3.1.0]: https://github.com/fiso64/sockseek/releases/tag/v3.1.0
