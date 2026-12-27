<!-- sockseek-help:start(ranking-and-filtering) -->

# Ranking and filtering

Sockseek supports filter as well as ranking configuration. 

A required condition filters files from search results. For example, `format = flac` rejects everything but FLAC files. In the interface, conditions are set under **Filtering** and **Ranking** when you search or start an automatic download, and their defaults under **Settings**.

Ranking (or "preferred") conditions start with the `pref-` prefix and change how results are **ranked**; they never filter anything out. Ranking affects how results are sorted when using "Relevance" sorting in the interface, and how results are chosen in [automatic downloads](./auto-downloads.md). For example, in an automatic download, `pref-format = flac` means Sockseek will prefer FLAC when available, but will still download MP3 if no FLAC files are found.

## Filtering

The only default required conditions are for the files to be audio:

```ini
format = mp3,flac,ogg,m4a,opus,wav,aac,alac
```

This only applies to the music search modes (Track Search, Album Search and the group modes); File Search starts with no filters at all.

## Ranking

The preferred conditions determine ranking. The defaults are:

```ini
# Prefer songs whose duration differs from the supplied one
# by at most 3 seconds.
pref-length-tol = 3

# Prefer files whose paths contain the exact title and album name,
# surrounded by boundary characters like punctuation (see below). 
# Disabling these is usually not recommended.
pref-strict-title = true
pref-strict-album = true

# Prefer results that aren't locked. This is only relevant for
# interactive searches in the interface. Automated downloads always
# ignore locked items.
pref-exclude-locked = true
```

When results differ in several preferences, they're ranked in this order:

1. Not from a downranked user (`pref-banned-users`)
2. Strict title, then strict album name, then strict artist name
3. For songs, preferred length (`pref-length-tol`, `pref-min-length`, `pref-max-length`)
4. From a preferred user (`pref-allowed-users`)
5. Format, then bitrate, sample rate and bit depth
6. Not locked

For example, with `pref-strict-title` enabled and `pref-format=flac`, an MP3 file that contains the song name still ranks above a FLAC file that doesn't.

> [!WARNING]
> The order of formats in a list has no effect. Both `pref-format = mp3,flac` and `pref-format = flac,mp3` give MP3 and FLAC equal preference.

To see why results rank as they do, search in the interface: **Other matches** shows which preferences the other results miss. On the command line, run a song search with `--print results-full`.

## Albums

For albums, required conditions on format, bitrate, sample rate and bit depth operate based on coverage: With `format = flac`, a folder with 9 FLAC files and 1 MP3 is accepted and ranks above a mostly-MP3 folder, and the selected folder is still downloaded as a whole. To require every audio file in the folder to satisfy the conditions, turn on **Every track must meet quality conditions** (`strict-album-quality`).

Preferred conditions like `pref-format = flac` only count for a folder when every audio file in it satisfies them.

## Setting conditions

See [the options reference](../reference/options.md#filtering-ranking) for all filtering and ranking options.

On the command line and in [list files](./auto-downloads.md#list-file), conditions can also be written as a semicolon-delimited string with `--cond` and `--pref`, e.g.:

```bash
--cond "br>=320; format=mp3,ogg; sr<96000; album-track-count>=8"
```

File Search starts with no file conditions. To set defaults for a particular search mode, use an auto-profile with an `input-type` or a `download-mode` condition. See [search defaults](../using-sockseek/configuration.md#search-defaults).

## Unknown metadata

Some info may be unavailable depending on the client used by the peer. For example, SoulseekQt and Nicotine+ send the bitrate only for lossy files like MP3, and the sample rate and bit depth only for lossless files like FLAC. This is why if you set a `min-bitrate`, Sockseek will still accept any file with **unknown** bitrate as a precaution.

To reject files when the bitrate, sample rate or bit depth you set a condition on is unknown, turn on **Reject unknown metadata** (`strict-conditions`).

This flag should be used with care: Together with `min-bitrate` it excludes most FLAC files, and together with `min-samplerate` most MP3 files.

## Strict-artist, strict-album, strict-title

These check that the result filepaths contain what you searched for, as a whole name rather than part of a longer one:

- **Artist** must appear anywhere in the file's path.
- **Album** must appear in the path. The file name doesn't count.
- For songs, **Title** must appear in the file name (without its extension).

Each comes as a requirement (`strict-title`, `strict-artist`, `strict-album`) and as a preference (`pref-strict-title`, `pref-strict-artist`, `pref-strict-album`). Casing and accents are ignored, and `_` counts as a space, as do characters that can't appear in file names on some systems, like `:` and `?`.

**Artist** must appear as the whole name in one piece, with a space or punctuation on each side (or the start/end of the text). Peers return files that contain the search words anywhere in their path. `Joe Yamanaka` matches `Joe Yamanaka - Best`, but not `Joe Hisaishi - Yamanaka Theme`.

**Title and album** are stricter: only punctuation (such as `-`, `(`, `)`, `[`, `]`, `.`, `,`), a folder separator, or the start or end of the text may surround them. A space alone is not enough (except after a number such as a track number or year). For `Song name` and `Ashita no Joe`:

- `01 Song name.flac`, `Artist - Song name (Live).flac`, `Artist - Ashita no Joe [FLAC]` and `1980 Ashita no Joe` match.
- `Song name II.flac` and `Ashita no Joe 2 Soundtrack` do not, because `II` and `2 Soundtrack` continue the name.

Some cases are handled specially:

- **Several artists** separated by `;` match if any one of them appears. Featured artists (`feat.`) are optional.
- **Self-titled songs and albums**, where the album has the artist's name, would match every folder of that artist. For these, the album folder (or the file name, for songs) must contain nothing but the name, apart from bracketed text, years and punctuation. `Led Zeppelin (Remaster)` matches, but `Led Zeppelin II` doesn't. Note that for Sockseek to be able to recognize that your input is self-titled in the first place, you must fill in both the artist and album/song inputs when searching.

## Other ranking heuristics

Sockseek uses other heuristics in addition to the `pref-strict-*` checks, most of which are not worth mentioning. The notable ones:

- **Incomplete albums.** Peers sometimes share only some tracks of an album. Sockseek takes the track count that most matching folders share as the reference, and ranks folders with fewer tracks below complete ones, after matching but before audio quality. This is **Prefer the most common track count** (`pref-common-track-count`), off by default except in automatic downloads.
- **Unrequested versions.** For songs, a file marked as a different version in brackets, such as `(Live)`, `(Remix)` or `[Instrumental]`, ranks below the original unless your search includes that word.
- **Near matches.** Results that contain your search terms loosely rank between strict matches and results that don't contain them.
- **Unreliable peers in automatic downloads.** A peer with 2 failed downloads in a run ranks lower; after 3, it's ignored.
- **Availability.** Among otherwise equal results, a free upload slot and a faster upload speed come first.

<!-- sockseek-help:end -->
