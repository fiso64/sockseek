# Options

These are general options and options for one-shot downloads. Daemon, interface and remote CLI settings are in [Daemon and remote CLI](daemon-options.md).

Each option is also a setting: drop the leading `--` to find it under **Settings** or to write it in the [config file](../using-sockseek/configuration.md#syntax).

<!-- sockseek-help:start(main) -->

## Soulseek Account and Session

```
--user <username>               Soulseek username (required)
--pass <password>               Soulseek password (required)
--password-file <path>          Read the Soulseek password from a file
--user-description <desc>       Soulseek profile description (default: a link to Sockseek)
--user-picture <path>           Soulseek profile picture (local image file)

--[no-]listen                   Accept incoming peer connections (default: on)
--listen-port <port>            Port for incoming connections (default: 49998)
--connect-timeout <ms>          Timeout used when logging in to Soulseek (default: 20000ms)
```

## Configuration and Profiles

```
-c, --config <path>             Set config file location. Set to 'none' to ignore config
--no-config                     Ignore any config file
--profile <names>               Configuration profile(s) to use. See `--help config`.
```

## Input

```
<input>                         A URL, search string, Soulseek link, or path to a local
                                CSV/list file. Run `--help input` to view the accepted inputs.
                                Can also be passed with -i, --input <input>
--input-type <type>             [csv|youtube|spotify|bandcamp|string|list|soulseek-link|
                                musicbrainz] (default: auto)
-s, --song                      Song mode for string input

-n, --number <maxtracks>        Download the first n tracks of a playlist
--offset <offset>               Skip a specified number of tracks
-r, --reverse                   Download tracks in reverse order
```

## Downloads

```
-o, --output-dir <path>         Download directory
--name-format <format>          Name format for downloaded files (default:
                                {list-folder}/{downloaded-folder}/{filename}).
                                See `--help name-format`
--on-complete <command>         Run a command when a download completes. See `--help
                                on-complete`
--write-playlist                Create an m3u playlist file for automatic downloads in the
                                output directory
--playlist-path <path>          Override default path for m3u playlist file. Use
                                {playlist-name} for the name of the playlist or other input.

--invalid-replace-str <str>     Replacement string for invalid path characters (default: space)
--[no-]incomplete-ext           Download to a temporary file and move it into place when
                                complete (default: on). Off writes directly to the destination.
--max-stale-time <ms>           Give up on an automatic download after this long without progress
                                (default: 30000). Files you pick in Search or peer Shares, and
                                files and folders from slsk:// links, wait for their peer instead.
--unknown-error-retries <num>   Extra attempts for a download that fails with a transient
                                error (default: 2). Files you pick in Search or peer Shares
                                wait without limit for a peer that is offline, has a full
                                queue or can't be reached.
```

### Album Downloads

```
-a, --album                     Album mode for string input and string lines in list files.
-t, --interactive               Interactively select folders. See --help shortcuts.
--album-track-count <num>       Specify the exact number of tracks in the album. Add a + or
                                - for inequalities, e.g '5+' for five or more tracks.
                                Spotify and Bandcamp album inputs automatically set it to
                                the album's exact track count.

--[no-]browse-folder            Automatically look up all files in the selected album folder
                                (default: on). When off, only the files found by the search
                                are downloaded, and album track counts and
                                --strict-album-quality are checked against those files alone.
                                A folder can then be rejected for too few tracks although it
                                has enough, or accepted although it has too many.
--incomplete-album-action <a>   What to do with completed album files when the album
                                does not complete. Values: 'move' to move to {configured
                                output dir}/failed, 'move:<path>' to move to a custom path,
                                'delete' to delete them, 'keep' to leave them where they
                                are, or 'auto' (default) to keep a folder downloaded from
                                search results or a peer's shares and move the rest.
                                --interactive picks are moved.
--strict-album-quality          Require every audio file in an album folder to satisfy
                                required quality conditions such as --format, bitrate, sample
                                rate, and bit depth. By default mixed-quality folders are
                                ranked by coverage.
--[no-]pref-common-track-count  Prefer album folders holding at least the track count most
                                matching folders share, so incomplete folders rank after
                                complete ones (default: off, except for automatic downloads
                                without --interactive)
--min-album-track-count <num>   Minimum number of tracks in an album folder
--max-album-track-count <num>   Maximum number of tracks in an album folder
--[no-]extract-min-tracks       For sources that report an album's track count, such as
                                Spotify, MusicBrainz or a chosen search suggestion: use it
                                as the minimum (default: on)
--[no-]extract-max-tracks       For sources that report an album's track count, such as
                                Spotify, MusicBrainz or a chosen search suggestion: use it
                                as the maximum (default: on)
--album-track-count-max-retries <num>
                                How many folders to try when a chosen folder turns out to
                                have the wrong number of tracks (default: 5)
```

### Group Downloads

```
-g, --group                     Group download mode: Find and download all distinct
                                songs associated with the provided artist, album, or title.
--group-length-tol <tol>        Max length tolerance in seconds to consider two tracks or
                                albums equal. (Default: 3)
--min-group-shares <num>        Minimum number of shares of a track or album for it to be
                                downloaded in group mode. (Default: 2)
--relax-filtering               Slightly relax file filtering in group mode to include
                                more results
```

## Search

These apply to the searches Sockseek sends to the Soulseek network.

```
--search-timeout <ms>           Stop a search attempt after this long without an accepted
                                response (default: 15000; 5000 for automatic downloads).
                                Fallback searches stop after at most 5000.
--response-limit <num>          Max accepted peer responses per search attempt (default: 250)
--concurrent-searches <num>     Max concurrent Soulseek searches (default: 2)
--searches-per-time <num>       Max searches per time interval. Higher values may cause
                                30-minute bans, see `--help notes`. (default: 34)
--searches-renew-time <sec>     Seconds after which the searches allowed by
                                --searches-per-time are available again.
                                See `--help notes`. (default: 220)
--[no-]remove-special-chars     Remove special characters from Soulseek search terms
                                (default: on)

--fallback-level <0-4>          Try other searches when no results are found. Applies to
                                manual searches and automatic downloads.
                                0: normal searches only
                                1: retry with the first artist, without feat./ft. credits
                                2: also try each remaining artist
                                3: also search with wildcards, to get past phrases the
                                server blocks (default)
                                4: also try broader searches for artist/album/title only and
                                relax length requirements.
--max-fallback-attempts <num>   Maximum fallback searches when no results are found (default: 8)
-d, --desperate                 Equivalent to --fallback-level 4
```

## Filtering & Ranking

Required conditions filter search results; preferred conditions rank the files that remain.

### Required

```
--format <formats>              Required file formats (default: common audio formats in the
                                music search modes; file search accepts any format). See also
                                --pref-format. Comma-separated, unordered. Prefix with '+ ' to append.
--min-bitrate <rate>            Minimum file bitrate
--max-bitrate <rate>            Maximum file bitrate
--min-samplerate <rate>         Minimum file sample rate
--max-samplerate <rate>         Maximum file sample rate
--min-bitdepth <depth>          Minimum bit depth
--max-bitdepth <depth>          Maximum bit depth
--length-tol <sec>              How many seconds shorter or longer a file may be than the
                                song, or than --min-length and --max-length if set.
                                -1 to disable (default: -1)
--min-length <sec>              Minimum song length. Not applied to albums
--max-length <sec>              Maximum song length. Not applied to albums
--[no-]accept-no-length         Accept files of unknown length when a length condition is set
                                (default: on)
--strict-conditions             Skip files with missing properties instead of accepting by
                                default; if --min-bitrate is set, ignores any files with
                                unknown bitrate. Warning: Available props depend on client

--strict-title                  Require track title in filename
--strict-artist                 Require artist in path. When the input artist contains
                                multiple artists split by ;, requires one only.
--strict-album                  Require album in folder path
--exclude-locked                Exclude locked files from search results (default: false)
--banned-users <list>           Users to ignore, comma-separated.
                                Prefix with '+ ' to append one exact name.
--allowed-users <list>          Users to allow, comma-separated.
                                Prefix with '+ ' to append one exact name.

--cond <conditions>             Semicolon-delimited required conditions
```

### Preferred

```
--pref-format <formats>         Preferred format(s) for ranking. Use --format to require
                                formats strictly. Comma-separated, unordered. Prefix with '+ ' to append.
--pref-min-bitrate <rate>       Preferred minimum bitrate
--pref-max-bitrate <rate>       Preferred maximum bitrate
--pref-min-samplerate <rate>    Preferred minimum sample rate
--pref-max-samplerate <rate>    Preferred maximum sample rate
--pref-min-bitdepth <depth>     Preferred minimum bit depth
--pref-max-bitdepth <depth>     Preferred maximum bit depth
--pref-length-tol <sec>         Prefer files at most this many seconds shorter or longer
                                than the song, or than --pref-min-length and
                                --pref-max-length if set. -1 to disable (default: 3)
--pref-min-length <sec>         Preferred minimum song length
--pref-max-length <sec>         Preferred maximum song length
--[no-]pref-accept-no-length    Count files of unknown length as satisfying the preferred
                                length conditions (default: on)

--[no-]pref-strict-title        Prefer filenames containing the track title (default: on)
--pref-strict-artist            Prefer file paths containing artist name
--[no-]pref-strict-album        Prefer folder paths containing album name (default: on)
--[no-]pref-exclude-locked      Prefer unlocked results (default: on)
--pref-banned-users <list>      Users to downrank, comma-separated.
                                Prefix with '+ ' to append one exact name.
--pref-allowed-users <list>     Users to prefer, comma-separated.
                                Prefix with '+ ' to append one exact name.

--pref <conditions>             Semicolon-delimited preferred conditions
```

## Automatic Downloads

These apply when Sockseek searches for a song, album or list and picks the files itself, from the command line, an automatic download in the interface, or a wishlist in Download mode. They don't affect the Search page.

### Preparing Searches

```
--remove-ft                     Remove 'feat.' and everything after it from titles and artists
                                before searching
--remove-brackets               Remove square-bracketed text from titles before searching
--extract-artist                Split titles like "Artist - Title" into artist and title
--parse-title <template>        Parse title fields with placeholders like {artist} - {title}
--regex <regex>                 Remove a regexp from all track titles and artist names.
                                Optionally specify a replacement regex after a semicolon.
                                Add 'T:', 'A:' or 'L:' at the start to only apply this to
                                the track title, artist, or album respectively. Prefix with
                                '+ ' to append a regex rule instead of replacing prior rules.
--artist-maybe-wrong            Performs an additional search without the artist name.
                                Useful for sources like SoundCloud where the "artist"
                                could just be an uploader. Note that when downloading a
                                YouTube playlist via URL, this option is set automatically
                                on a per-track basis, so it is best kept off in that case.
--upgrade-to-album              Upgrade song-shaped sources such as CSV song rows or Spotify
                                playlist tracks into album jobs when possible.
```

### Choosing Files

```
--max-retries <num>             Max files or folders to try for one song or album before
                                giving up (default: 10)
--fails-to-downrank <num>       Failed downloads from a peer within one job before its files
                                rank lower (default: 2)
--fails-to-ignore <num>         Failed downloads from a peer within one job before its files
                                are skipped (default: 3)

--fast-search                   Begin downloading as soon as a file satisfying the preferred
                                conditions is found. Only for song downloads.
--fast-search-delay <ms>        Delay before accepting fast-search candidates (default: 300)
--fast-search-min-up-speed <n>  Minimum upload speed for fast-search candidates (default: 1)
```

### Skipping Existing Files

Before downloading a song or album, Sockseek checks whether it was downloaded before. Inputs that keep an index are checked against it.

A server also keeps a record of every song and album it has downloaded, and checks it first. A song is recognized by its artist and title, an album by its artist and name. Downloading with `--no-skip-existing` replaces what the record holds.

```
--[no-]skip-existing            Skip songs and albums downloaded before (default: on)
--skip-check <check>            Conditions an existing file must meet to be skipped:
                                off|required|preferred (default: off). With off, a record
                                of the download is enough, even if the file was moved or
                                deleted.
                                Otherwise the file must still exist and meet the required
                                or the required and preferred conditions.

--skip-not-found                Skip searching for tracks that the index records as not found
                                in an earlier run
--[no-]write-index              Create/update the Sockseek index, the record of what was
                                downloaded for an input (default when using compatible inputs)
--index-path <path>             Override default path for Sockseek index. Use
                                {playlist-name} for the name of the playlist or other input.
```

### yt-dlp Fallback

```
--yt-dlp-fallback               Use yt-dlp to download songs that weren't found on
                                Soulseek. yt-dlp must be available from the command line.
                                Works on any input containing songs; albums not supported.
                                Runs a YouTube search and downloads the first result. For
                                YouTube inputs, downloads directly by ID instead.
--yt-dlp-argument <str>         The command line arguments when running yt-dlp. Default:
                                "{id}" -f bestaudio/best -o "{savepath-noext}.%(ext)s" -x
                                Available vars are: {id}, {savedir}, {savepath},
                                {savepath-noext}.
                                Note that -x causes yt-dlp to download webms in case ffmpeg
                                is unavailable.
```

## Extractors

Extractors read inputs such as playlists and CSV files.

```
--concurrent-extractors <num>   Max inputs read from their source at the same time
                                (default: 4)
--remove-from-source            Remove downloaded tracks from the source Spotify playlist or
                                CSV file
```

### Spotify

```
--spotify-id <id>               Spotify client ID
--spotify-secret <secret>       Spotify client secret
--spotify-secret-file <path>    Read the Spotify client secret from a file
--spotify-refresh <token>       Spotify refresh token, from sockseek spotify-login
```

### YouTube

```
--youtube-key <key>             YouTube Data API key
--youtube-key-file <path>       Read the YouTube Data API key from a file
--get-deleted                   Attempt to retrieve titles of deleted videos from wayback
                                machine. Requires yt-dlp.
--deleted-only                  Only retrieve & download deleted music.
```

### Bandcamp

```
--from-html <path>              Read Bandcamp page HTML from a local file
```

### MusicBrainz

```
--release-types <list>          For an artist, the types of releases to download, as a
                                comma-separated list (default: albums,eps,singles):
                                albums, eps, singles, remixes, live, compilations, demos,
                                other or all
--appearances                   For an artist, also download the releases of others that have
                                a song of the artist's found on none of their own
--song-appearances              For an artist, also download their songs found on none of
                                their own releases, without the rest of the release. Of
                                this and --appearances, the last one given applies.
```

### SoundCloud

```
--soundcloud-token <token>      SoundCloud OAuth token
```

### CSV Files

```
--artist-col <name>             Artist column name
--title-col <name>              Track title column name
--album-col <name>              Album column name
--length-col <name>             Track length column name
--album-track-count-col <name>  Album track count column name (sets --album-track-count)
--yt-desc-col <name>            YouTube description column (improves --yt-parse)
--yt-id-col <name>              YouTube video id column (improves --yt-parse)

--time-format <format>          Time format in Length column of the CSV file (e.g h:m:s.ms
                                for durations like 1:04:35.123). Default: auto (seconds,
                                m:s or h:m:s)
--yt-parse                      Enable if the CSV contains YouTube video titles and channel
                                names; attempt to parse them into title and artist names.
```

## Logging

```
-v, --verbose                   Print debug logs
-vv, --trace                    Print trace-level debug info
--debug                         Alias for --verbose
--log-file <path>               Write debug logs to a file
```

## Printing

```
--[no-]progress                 Show progress bars and percentages (default: on)
--progress-json                 Print progress events as JSON lines
--print <option>                Print jobs or search results instead of downloading:
                                'jobs': Print input jobs after extraction/preprocessing
                                'jobs-full': Print extended information about input jobs
                                'results': Print search results satisfying file conditions
                                'results-full': Print search results including full paths.
                                'json': Print first result in json format
                                'json-all': Print json of all results in sorted order
                                'link': Print first result slsk:// link
                                'index': Print Sockseek index as formatted json
                                'index-failed': Print failed downloads from Sockseek index
--print-jobs                    Alias for --print jobs
--print-jobs-full               Alias for --print jobs-full
--print-results                 Alias for --print results
--print-results-full            Alias for --print results-full
--print-link                    Alias for --print link
--print-json                    Alias for --print json
--print-json-full               Alias for --print json-all

--mock-files-dir <path>         Directory containing files to simulate download results
--[no-]mock-files-read-tags     Read audio tags when simulating (default: on). Off reads
                                only filenames, which is much faster.
--mock-files-slow               Simulate slow mock-file downloads and folder browses
--mock-files-fail-downloads <n> Simulate n failed mock-file downloads
```

<!-- sockseek-help:end -->

<!-- sockseek-help:start(cli-notes) -->
## CLI Notes

- Every on/off option can be turned off with `no-`, e.g. `--no-interactive`, or by setting it to false, e.g. `--interactive false`. Options listed as `--[no-]name` are on by default.
- Single-character flags can be combined, e.g. `-at` for `-a -t`.

<!-- sockseek-help:end -->
