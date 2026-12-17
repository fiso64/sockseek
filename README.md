# Sockseek

Sockseek is a self-hosted Soulseek client. Run the daemon to search, download, share files and chat from the WebUI or the CLI.

![The WebUI overview](docs/pages/screenshots/overview.png)

---

<table>
  <tr>
    <td width="50%"><img alt="Album search results" src="docs/pages/screenshots/search-results.png"></td>
    <td width="50%"><img alt="Downloads in progress" src="docs/pages/screenshots/downloads.png"></td>
  </tr>
  <tr>
    <td width="50%" valign="top"><strong>Search</strong><br><em>Results can be ranked by relevance, then by what you prefer, like FLAC over MP3.</em></td>
    <td width="50%" valign="top"><strong>Downloads</strong><br><em>You can download things.</em></td>
  </tr>
</table>
<table>
  <tr>
    <td width="50%"><img alt="Browsing a user's shares" src="docs/pages/screenshots/shares.png"></td>
    <td width="50%"><img alt="Album suggestions with covers while typing a search" src="docs/pages/screenshots/search-suggestions.png"></td>
  </tr>
  <tr>
    <td width="50%" valign="top"><strong>Shares</strong><br><em>Browse a user's shared folders and download from them.</em></td>
    <td width="50%" valign="top"><strong>Search completions</strong><br><em>The search bar completes songs, albums and artists. Completions are comprehensive and completely private.</em></td>
  </tr>
</table>
<table>
  <tr>
    <td width="50%"><img alt="A wishlist with downloaded and remaining albums" src="docs/pages/screenshots/wishlists.png"></td>
    <td width="50%"></td>
  </tr>
  <tr>
    <td width="50%" valign="top"><strong>Wishlists</strong><br><em>Wishlists can keep searching for music nobody shares yet, follow artists for new releases, and keep playlists in sync.</em></td>
    <td width="50%"></td>
  </tr>
</table>

## Why Sockseek

- It's fast. 
- Works like a classic Soulseek client when you want to browse and pick files yourself, and adds tools that make finding and downloading music easier.
- Search results can be ranked by relevance, so the album or song you searched for appears above results that only happen to contain the same words. You can also tell it what you prefer, like FLAC over MP3.
- Search has modes for songs, albums and plain files. It can also group copies of the same album or song, so that an artist search reads like a discography.
- Supports bulk downloads from a playlist (e.g., from Spotify or YouTube), or a CSV file. 
- Wishlists can keep searching for music nobody shares yet and optionally automatically download when a matching item appears. They can also be used to follow artists for new releases.
- Very configurable. For example, downloads can be organized into folders by a format you define.

> [!NOTE]
> This is the 4.0 beta. Its manual is published at [fiso64.github.io/sockseek](https://fiso64.github.io/sockseek/).
> For the released 3.x version, see the [3.x README](https://github.com/fiso64/sockseek/blob/v3.1.0/README.md). [Coming from 3.x](https://fiso64.github.io/sockseek/using-sockseek/coming-from-v3) lists what changed.

## Getting started

The [getting started guide](https://fiso64.github.io/sockseek/) covers both the daemon and the local CLI.

## Soon

Upcoming features:

- A proper desktop app.
- Soulseek protocol extensions. For example, [shared playlists](https://github.com/fiso64/sockseek/discussions/199).

More details [here](https://github.com/users/fiso64/projects/1/views/7).

## Old names

This project started as `slsk-batchdl`. That was a mouthful, so I renamed it to `sldl`. But that name implied a download utility, and since version 4 it's a full client, so it needed a new name again. I chose Sockseek because I don't know how to name things and I'm just a silly little guy.

## Acknowledgments

- [Soulseek.NET](https://github.com/jpdillingham/Soulseek.NET), the Soulseek protocol library Sockseek is built on.
- [slskd](https://github.com/slskd/slskd), for UI inspiration.
- [Nicotine+](https://github.com/nicotine-plus/nicotine-plus) and slskd, as references for backend behaviour and protocol correctness.
