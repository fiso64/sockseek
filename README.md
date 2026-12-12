# Sockseek

Sockseek is a self-hosted Soulseek client. Run the daemon to search, download, share files and chat from the WebUI or the CLI.

![The WebUI overview](docs/pages/screenshots/overview.png)

<table>
  <tr>
    <td><img src="docs/pages/screenshots/search-results.png" alt="Album search results"></td>
    <td><img src="docs/pages/screenshots/downloads.png" alt="Downloads in progress"></td>
  </tr>
  <tr>
    <td><img src="docs/pages/screenshots/shares.png" alt="Browsing a user's shares"></td>
    <td><img src="docs/pages/screenshots/search-suggestions.png" alt="Album suggestions with covers while typing a search"></td>
  </tr>
</table>

## Why Sockseek

- It's fast. 
- Works like a classic Soulseek client when you want to browse and pick files yourself, and adds tools that make finding and downloading music easier.
  - For example, the search bar provides search result completions for songs, albums, and artists. Completions are fast and comprehensive, and completely private.
- Search results can be ranked by relevance, so the album or song you searched for appears above results that only happen to contain the same words. You can also tell it what you prefer, like FLAC over MP3.
- Search has modes for songs, albums and plain files. It can also group copies of the same album or song, so that an artist search reads like a discography.
- Supports bulk downloads from a playlist (e.g., from Spotify or YouTube), or a CSV file.
- Very configurable. For example, downloads can be organized into folders by a format you define.

> [!NOTE]
> This is the 4.0 beta. Its manual is published at [fiso64.github.io/sockseek](https://fiso64.github.io/sockseek/).
> For the released 3.x version, see the [3.x README](https://github.com/fiso64/sockseek/blob/v3.1.0/README.md). [Coming from 3.x](https://fiso64.github.io/sockseek/using-sockseek/coming-from-v3) lists what changed.

## Getting started

The [getting started guide](https://fiso64.github.io/sockseek/) covers both the daemon and the local CLI.

### Desktop UI

Want a desktop client, or a graphical interface for the download tool? Run this in a terminal on your own computer and open the WebUI in your browser:

```sh
sockseek daemon --no-auth
```

The [desktop UI section](https://fiso64.github.io/sockseek/#desktop-ui) has the steps. Sockseek will soon be packaged as a proper desktop app.

### One-shot CLI downloads

You can run individual or bulk downloads without a running daemon. Configure your Soulseek credentials and run:

```sh
sockseek "Artist - Album Title" -t
```

See [one-shot downloads](https://fiso64.github.io/sockseek/using-sockseek/one-shot), [configuration](https://fiso64.github.io/sockseek/using-sockseek/configuration), or the [CLI options](https://fiso64.github.io/sockseek/reference/options). Run `sockseek --help` for terminal help.

## Soon

Upcoming features:

- Wishlists that can search periodically and download automatically.
- A proper desktop app.
- Soulseek protocol extensions. For example, [shared playlists](https://github.com/fiso64/sockseek/discussions/199).

More details [here](https://github.com/users/fiso64/projects/1/views/7).

## Old names

This project started as `slsk-batchdl`. That was a mouthful, so I renamed it to `sldl`. But that name implied a download utility, and since version 4 it's a full client, so it needed a new name again. I chose Sockseek because I don't know how to name things and I'm just a silly little guy.

## Acknowledgments

- [Soulseek.NET](https://github.com/jpdillingham/Soulseek.NET), the Soulseek protocol library Sockseek is built on.
- [slskd](https://github.com/slskd/slskd), for UI inspiration.
- [Nicotine+](https://github.com/nicotine-plus/nicotine-plus) and slskd, as references for backend behaviour and protocol correctness.
