<!-- sockseek-help:start(download-modes) -->

# Download modes

There are five download modes: Track Search, Album Search, Song Groups, Album Groups, and File Search. In the interface, choose the mode for the next search in the search bar, and set the default with the `web-default-search-mode` setting. For [automatic downloads](./auto-downloads.md), sources usually decide for themselves whether they contain songs or albums. On the command line, string inputs are treated as albums by default.

## Track Search

Downloads one file per item. It is the default for playlists from streaming platforms and CSV song lists. A list of songs can be downloaded as albums instead with **Upgrade song items to albums** (`upgrade-to-album`); albums are deduplicated.

On the command line, use `-s`/`--song` for a string or list input that should be treated as a song search:

```bash
sockseek "Artist - Song Name" -s
```

## Album Search

Downloads whole folders. It is the default for album sources such as Spotify and Bandcamp album links and CSV album rows, and for string inputs on the command line.

On the command line, add `-t` to pick the folder yourself:

```bash
sockseek "Artist - Album Name" -t
```

See [Album options](../reference/options.md#album-downloads) for album-specific options.

## Album Groups

Sockseek groups the folders returned by Soulseek and downloads one of each distinct album, starting with the one shared by the most peers.

Folders are grouped by their track count and track lengths, each within the **Grouping tolerance** (`group-length-tol`, 3 seconds by default). When lengths can't tell albums apart, as with a single track, titles must match too. Within a group, the versions are ranked by your other preferences.

**Minimum sharers** (`min-group-shares`) is 2 by default, meaning that albums shared by only one user are ignored. Album Groups can be used to find the most common version of a particular album, or to download the most popular (or all) albums by an artist.

On the command line, Album Groups is `-g`/`--group`. Pair it with `-t`/`--interactive` to pick the version of the album in each group and skip groups you don't want:

```bash
sockseek "artist=Artist Name" -gt
```

See [Grouping options](../reference/options.md#group-downloads) for group options.

## Song Groups

Sockseek groups the files returned by Soulseek and downloads one of each distinct song, starting with the one shared by the most peers.

Files are grouped by the artist and title read from each file name, with lengths within the **Grouping tolerance** (`group-length-tol`, 3 seconds by default).

As in Album Groups, **Minimum sharers** (`min-group-shares`) is 2 by default, meaning that songs shared by only one user are ignored. This mode is useful for downloading all songs by an artist available on Soulseek.

On the command line, Song Groups is `--group --song`, or `-gs` for short:

```bash
sockseek "artist=Artist Name" -gs
```

See [Grouping options](../reference/options.md#group-downloads) for group options.

## File Search

This mode is only available in the interface and behaves much like the usual search in clients like SoulseekQt and Nicotine+. Unlike the music modes, it sets no default filters for music, and does no special [ranking](./ranking-and-filtering.md) of search results beyond the sorting you chose (like by speed or by file size). This mode is useful when you're looking for non-music downloads, like PDFs or videos.

<!-- sockseek-help:end -->
