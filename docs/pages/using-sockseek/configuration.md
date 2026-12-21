<!-- sockseek-help:start(config) -->

# Configuration

## Config Location

Sockseek will look for a file named `sockseek.conf` in the following locations:

- `~/.config/sockseek/sockseek.conf` (Any platform)
- `%APPDATA%\sockseek\sockseek.conf` (Windows only)
- `$XDG_CONFIG_HOME/sockseek/sockseek.conf`
- `{sockseek executable dir}/sockseek.conf`

The [installation guides](../index.md#on-a-server) give the location for Docker, Debian and NixOS.

Use `--config <path>` to choose a config file, `--config none` or `--no-config` to skip config loading.

The daemon automatically reloads config changes; share changes start a rescan, and some settings still require a restart. Changes made on the Settings page are kept separately: see [settings](./settings.md).

## Syntax

Example config file:

```ini
username = your-username
password = your-password
pref-format = flac
fast-search = true
```

Every command-line option is also a config setting: drop the leading `--` and write it as `name = value`. For example `--pref-format flac` becomes `pref-format = flac`, and a flag such as `--fast-search` becomes `fast-search = true`. See [options](../reference/options.md) for everything you can set, and [daemon options](../reference/daemon-options.md#daemon-options) for the daemon, web interface and sharing settings.

Lines starting with `#` will be treated as comments. Tildes in paths are expanded as the user
directory (even on Windows). Path settings also support `{bindir}` for the Sockseek binary directory
and `{configdir}` for the directory containing the active config file.

## Configuration profiles

Sockseek supports configuration profiles:

```ini
[lossless]
pref-format = flac,wav
```

To use the above profile, choose it in the profile menu when you search or download, or pass `--profile lossless` on the command line. This applies all of its options. Options given on the command line still take precedence.

To list all configured profiles on the command line, run `--profile help`.

Some settings apply to the whole Sockseek process rather than to one download, for example `user-description`, `user-picture`, `concurrent-searches` and `log-file`. They take effect only when the profile is chosen at startup, as in `sockseek daemon --profile name`. A profile containing them cannot be an auto-profile or be selected for a single download in the interface or remote CLI.

## Auto-profiles

Profiles can be activated automatically based on a few simple conditions. For example:

```ini
# never automatically cancel album downloads picked from the search bar
[no-stale]
profile-cond = input-type == "manual-search" && download-mode == "album"
max-stale-time = 9999999

# download to another location for YouTube
[youtube]
profile-cond = input-type == "youtube"
output-dir = ~/downloads/sockseek-youtube

# use structural naming for non-music downloads
[generic-layout]
profile-cond = download-mode == "generic"
name-format = {peer-username}/{foldername}/{filename}
```

The following operators are supported for use in `profile-cond`: `&&`, `||`, `==`, `!=`, `!{bool}`.
The following variables are available:

```
input-type        "youtube"|"csv"|"string"|"bandcamp"|"spotify"|"list"|
                  "musicbrainz"|"soulseek-link"|"manual-search"|
                  "peer-shares"|"lidarr"|"none"
download-mode     "song"|"song-groups"|"album"|"album-groups"|"generic"
album             bool
group             bool
interactive       bool
progress-json     bool
no-progress       bool
```

`interactive`, `progress-json` and `no-progress` describe a command-line run and are always false in the daemon. Searches you start in the interface have the input type `manual-search`.

### Search defaults

Use `input-type == "manual-search"` in an auto-profile to set defaults for the search bar. Add a `download-mode` condition to tailor the defaults for one search mode.

```ini
[search]
profile-cond = input-type == "manual-search"
search-timeout = 20000
pref-format = flac

[album-search]
profile-cond = input-type == "manual-search" && download-mode == "album"
name-format = {albumartist(/)album(/)track(. )title|(missing-tags/)slsk-foldername(/)slsk-filename}
```

## Lists

Lists can be written on a single line, separated by commas:

```ini
banned-users = Alice,Bob
```

Or multiline:
```ini
banned-users =
  - Alice
  - Bob
```

Leave the list empty (for example, `banned-users =` on its own line) to clear inherited items. Use `= +` to append to the current list, including values inherited from another profile. Commas and leading plus signs inside an item are literal.

```ini
[weekend]
allowed-users = +
    - Bob
    - + Friends
```

## Multiline text

For a string setting, put `|` after the equals sign and indent the text below it.

```ini
user-description = |
  Blah
  Blah blah blah

  music!
```

<!-- sockseek-help:end -->
