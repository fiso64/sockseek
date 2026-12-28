<!-- sockseek-help:start(input) -->

# Automatic downloads and inputs

Sockseek can download automatically and in bulk. You give it an input, such as a search string, a playlist link or a CSV file, and for each item it searches, picks the best match using your [ranking and filtering](./ranking-and-filtering.md) conditions, and downloads it.

- In the interface, open **Searches → Automatic download**.
- On the command line, every download works this way, unless you add `-t`/`--interactive` to pick album folders yourself.

The rest of this page lists the input types. The command line usually detects the type of an input; to set it, use `--input-type`.

## CSV file

A CSV file listing songs or albums.

In the CSV file, rows with a track title are song downloads, and rows without a title are treated as album downloads. Only a title or album column is required in the CSV file (extra info may improve search results). If the columns have common names (like 'Artist', 'Title', 'Album', 'Length', etc) they are found automatically. Otherwise, name at least the title or album column, under **Column mapping** in the interface or with `--title-col` or `--album-col` on the command line.

See [CSV options](../reference/options.md#csv-files) for all options.

## YouTube

A YouTube playlist URL.

The default method to retrieve playlists might not reliably return all videos. If you're having issues, use the official API by setting `youtube-key`.

### Getting a YouTube API key

YouTube playlists download without a key. Set one up only if the default method stops working or misses videos.

1. Open https://console.cloud.google.com and create a project, or pick an existing one.
2. Go to **APIs & Services > Library**, search for **YouTube Data API v3** and click **Enable**.
3. Go to **APIs & Services > Credentials**, click **Create credentials** and choose **API key**.
4. Set `youtube-key` to the key, in Settings or in the config file. To keep it out of the config file, put it in a file of its own and set `youtube-key-file` to that file's path instead.

The key needs no billing account. You can restrict it to the YouTube Data API v3 on its Credentials page.

See [YouTube options](../reference/options.md#youtube) for all options.

## Spotify

Spotify inputs support:

- Album URLs
- Your own playlists, and playlists you collaborate on
- Liked songs (`sockseek spotify-likes` on the command line)
- Liked albums (`sockseek spotify-albums` on the command line)

Spotify only shows a playlist's tracks to its owner and collaborators. To download someone else's playlist, export it to a CSV file with a Spotify-to-CSV converter and download that instead.

### Setting up Spotify

Sockseek needs a Spotify app of your own, and the Spotify account that owns the app needs Premium.

1. Create an app at https://developer.spotify.com/dashboard with the redirect URI `http://127.0.0.1:48721/callback`, exactly as written. Spotify rejects `localhost`, and its dashboard sometimes changes `127.0.0.1` to `localhost` when you reload the page, so check it before saving.
2. Set `spotify-id` and `spotify-secret` to the app's client ID and secret, in Settings or in the config file. That's enough for albums.
3. For playlists and liked music, log in once. On a computer with a browser, run:

   ```bash
   sockseek spotify-login --spotify-id <id> --spotify-secret <secret>
   ```

   Log in on the page that opens, then set `spotify-refresh` to the token it prints.

The login only works in a browser on the computer that runs the command. If Sockseek runs on a server, run the command on your own computer and copy the token to the server's settings.

See [Spotify options](../reference/options.md#spotify) for all options.

## Bandcamp

Bandcamp inputs support:

- Track URLs
- Album URLs
- Artist URLs, to download all albums by the artist.
- Wishlist URLs, to download all albums on the wishlist.

Artist and wishlist URLs show which releases are single tracks, but not how many tracks an album has. Sockseek can then pick a folder with more tracks than the album. To prevent that, set a maximum **Track count** (`max-album-track-count`) for the download.

Extraction might fail due to Cloudflare; on the command line, download the HTML to a local file and point Sockseek to it using `--from-html` in case of issues.

<!-- Uncomment if it gains more than one option: See [Bandcamp options](../reference/options.md#bandcamp) for all options. -->

## MusicBrainz

MusicBrainz inputs support:

- `/release/...` URLs
- `/release-group/...` URLs, where it picks the most common version of the album.
- `/collection/...` URLs, to download a list of albums.
- `/artist/...` URLs, to download an artist's releases.

### Artists

Downloading an artist needs a Sockseek server with `index-relations` on. The server reads the artist's releases from its index.

In the interface, use **Artist**. On the command line, give the artist's MusicBrainz link.

The artist's official releases are downloaded, newest first. Choose the types to download. The default is **Albums**, **EPs** and **Singles**.

- **Albums**, **EPs** and **Singles** are the formats.
- **Remixes**, **Live**, **Compilations** and **Demos** also include releases of that kind in the chosen formats. **Albums** with **Remixes** includes remix albums, but not remix singles.
- **Other** also includes the rest, such as DJ mixes, interviews and broadcasts.
- **Appearances (releases)** also includes releases of other artists, such as compilations, that have a song of the artist's found on none of the artist's own releases.
- **Appearances (songs)** also includes the artist's songs found only on releases of other artists, without the rest of the release.

On the command line, list the types with `--release-types`, or use `--release-types all` for every type. Add `--appearances` for the releases the artist appears on, or `--song-appearances` for only the songs.

```bash
sockseek "https://musicbrainz.org/artist/a74b1b7f-71a5-4011-9441-d0b5e4122711" --release-types albums,eps,remixes --song-appearances
```

Set an item limit (`-n`) to download only the newest releases.

## SoundCloud

SoundCloud inputs support:

- Track URLs
- Public and private playlist URLs

Requires a SoundCloud OAuth token in `soundcloud-token`, also for public items.

When a track has no publisher artist, the artist is taken from titles like "Artist - Title", falling back to the uploader's name.

<!-- Uncomment if it gains more than one option: See [SoundCloud options](../reference/options.md#soundcloud) for all options. -->

### Getting the OAuth token

<details>
  <summary>Click to expand</summary>

1. Log in to https://soundcloud.com in your browser.
2. Open the developer tools (F12) and go to the Storage tab (Application in Chrome).
3. Under Cookies > https://soundcloud.com, copy the value of `oauth_token`.

Set `soundcloud-token` to it, in Settings or in the config file:

```ini
soundcloud-token = <your-token>
```

</details>

## Soulseek Link

A direct path starting with `slsk://`. By default, a path ending in `/` is an ordinary
folder download and a path without it is an ordinary exact-file download. On the command line, use `--song`
or `--album` to request music-specific handling. `--song` rejects directory links;
`--album` treats the supplied remote path as the selected album directory, whether or
not it has a trailing slash.

## Search string

A string input is a name of the track, album, or artist to search for, given on the command line or as a line of a [list file](#list-file). In the interface, an automatic download asks for the artist and title in separate fields, and the search bar splits `Artist - Title` as in the second form below. Strings come in these forms:

1.
   Arbitrary search queries (like what you would type in the Soulseek search bar), e.g. `blah blah`.

   _This is equivalent to `album=blah blah` by default, and to `title=blah blah` in song mode (`-s`/`--song`)._

2.
   An artist-album or artist-song combination, separated by a hyphen with spaces ` - `:

   - `Artist - Album` downloads an album
   - `Artist - Song` downloads a song in song mode

   It's always better to split the artist from song/album like this when you want to provide an artist due to [ranking and filtering](./ranking-and-filtering.md).

   _This is equivalent to `artist=Artist, album=Album` in the first case, and to `artist=Artist, title=Song` in the second case._

   On the command line, quote the whole string: `sockseek "Artist - Album"`.

3.
   A comma-separated list of properties, like `title=Song Name, artist=Artist Name, length=215`.
   With an `album` field (and no `title`) it's treated as an album download. With a `title` field it's treated as a song download (even if it includes an `album` field).

Accepted fields are:
- Song title `title`
- Artist name `artist`
- Album name `album`
- Song `length` (in seconds)
<!-- Technically supports two others, but album-track-count is better passed as a condition, and artist-maybe-wrong is quite niche, need to think how to explain it. -->

Notes:
- You can combine the second and third form, e.g. `Artist - Song, length=123` is the same as `artist=Artist, title=Song, length=123` in `--song` mode.
- You can use `sockseek "artist=Artist, title=Song" --album` if you want `title=` to act as an album search hint, i.e. you want to search for an album by the name of one of its tracks.

## List file

A text file listing items of any supported input type. On the command line, list inputs **must be manually activated** with `--input-type=list`.

Each line has an input followed by optional required and preferred conditions. Separate the fields with at least two spaces or a tab.

```
Any input type       conditions (optional)      pref. conditions (optional)
```

Here is an example list file:

```yaml
Artist - Album    strict-album=true; album-track-count>=13     br >= 320

# Use s: for one song, or --song to treat all unprefixed string entries as songs.
s:Artist - Song   strict-title=true

# Any other input type is also accepted:
path/to/tracks.csv
https://www.youtube.com/playlist?list=blah

# Quote a field to preserve repeated spaces within it:
s:"Artist - Song  (Live)"   "strict-title=true; format=flac"
```

The conditions are added on top of the configured conditions and can be omitted. Lines starting with `#` are treated as comments and ignored.

<!-- sockseek-help:end -->
