# Wishlists

A wishlist is a list of music Sockseek keeps working on in the background:

- **Finds what nobody shares yet.** An item is searched for again and again until someone has it, like a wishlist in other Soulseek clients.
- **Downloads it for you.** In **Download** mode the best match is downloaded as soon as it turns up, with the same [ranking and filtering](./ranking-and-filtering.md) as an [automatic download](./auto-downloads.md). In **Search only** mode the results are kept for you to choose from.
- **Keeps a playlist in sync.** Add a playlist link or a CSV file and every song in it is downloaded, including songs added to the playlist later.
- **Follows an artist.** Add an [artist](auto-downloads.md#artists) and the artist's albums are downloaded, including those released later, once the server's index knows them.

Wishlists work in the background, so they need Sockseek running as a [server](../using-sockseek/daemon.md), not a one-shot command.

## What a wishlist takes

Songs and albums. A wishlist in **Download** mode also takes playlist links, CSV files, list files and artists. A file given by its path is read on the daemon's machine; a file uploaded in the interface is kept as it was uploaded and does not change.

Conditions set on one item apply on top of the wishlist's settings, to that item only.

A song or album search can be put on a wishlist. It keeps the conditions of the search.

## Playlists, files and artists

A playlist, file or artist is read as soon as it is added. Each song or album it lists becomes an item under it, searched for and downloaded like one you added yourself.

A song or album can be excluded. It is not searched for, and stays excluded when the source is read again. **Review**, when adding or editing a playlist, file or artist, lists what it holds and sets which of them are excluded.

**New releases only**, when adding an artist or changing what to get of one, excludes everything the artist has released so far.

With **Run automatically** on, the source is read again once a day. What it lists newly is added, and what it no longer lists is dropped unless it was downloaded or excluded.

## When items are searched for

A new item is searched for at once, unless **Search on add** is off. The same goes for the songs and albums of a playlist, file or artist, when it is added and when a later read finds new ones. After that, Sockseek searches for one item per interval, taking the items of all wishlists with **Run automatically** on in turn, the songs and albums of playlists, files and artists among them. The Soulseek server sets the interval, usually around 12 minutes, so 100 waiting items take about 20 hours per pass.

**Run now** runs every item still wanted and reads playlists, files and artists again. A wishlist with **Run automatically** off is searched only this way.

In **Search only** mode an item is searched for again until you download from its results.

Music the server has downloaded is not downloaded again, whichever wishlist or download asked for it.

## Wrong downloads

Use **Wrong download** on the item or on the page of its download:

- **Download again** searches for it and downloads it without the peer the download came from. The peer stays excluded for that item. To change its conditions before the search, use **Edit options first**.
- **Remove from wishlist** removes the item. A song or album of a playlist, file or artist has **Exclude from wishlist** instead.

You can delete the downloaded files at the same time.

For a song or album of a playlist, file or artist, use **Download again with options** instead. The excluded peer and the options apply to that one new download only.

On the command line, use `sockseek job wrong <id>`, with `--no-search` to not download it again.

## From the command line

`sockseek wishlist` manages wishlists on a running daemon; see `sockseek --help wishlist`.
