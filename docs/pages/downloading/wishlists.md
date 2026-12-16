# Wishlists

A wishlist is a list of music Sockseek keeps working on in the background. It does three things:

- **Finds what nobody shares yet.** An item is searched for again and again until someone has it, like a wishlist in other Soulseek clients.
- **Downloads it for you.** In **Download** mode the best match is downloaded as soon as it turns up, with the same [ranking and filtering](./ranking-and-filtering.md) as an [automatic download](./auto-downloads.md). In **Search only** mode the results are kept for you to choose from.
- **Keeps a playlist in sync.** Add a playlist link or a CSV file and every song in it is downloaded. The source is read again once a day, so songs added to the playlist later are downloaded too.
- **Follows an artist.** Add a [MusicBrainz artist link](auto-downloads.md#artists) and the artist's albums are downloaded, including those released later, once the server's index knows them.

Wishlists need a running [daemon](../using-sockseek/daemon.md). In the WebUI they are under **Wishlists**; on a phone, under **Searches**.

## What a wishlist takes

Songs and albums. A wishlist in **Download** mode also takes playlist links, CSV files and list files. A file given by its path is read on the daemon's machine; a file uploaded in the WebUI is kept as it was uploaded and does not change.

Conditions set on one item apply on top of the wishlist's settings, to that item only.

## Playlists, files and artists

A playlist, file or artist is read as soon as it is added, and shows as one item that opens into the songs or albums it lists. Each of those is searched for, downloaded and shown like an item you added yourself.

To leave one out, exclude it with the **×** on its row. It is not searched for and stays excluded when the source is read again; the **+** on its row wants it again. When adding a playlist, file or artist with **More…**, **Review** shows what it lists first: what you untick there is excluded from the start. **Review** when editing one shows what is excluded now, and saving excludes exactly what is unticked.

To get only an artist's future releases, tick **New releases only** when adding the artist. Everything the artist has released so far is excluded.

The source is read again once a day. What it lists newly is added, and what it no longer lists is dropped unless it was downloaded or excluded.

A song or album search can be put on a wishlist from its results, with **Wishlist**. It keeps the conditions of the search.

## When items are searched for

A new item is searched for at once, unless **Search on add** is off. The same goes for the songs and albums of a playlist, file or artist, when it is added and when a later read finds new ones. After that, Sockseek searches for one item per interval, taking the items of all wishlists with **Run automatically** on in turn, the songs and albums of playlists, files and artists among them. The Soulseek server sets the interval, usually around 12 minutes, so 100 waiting items take about 20 hours per pass.

**Run now** runs every item still wanted and reads playlists, files and artists again. A wishlist with **Run automatically** off is searched only this way.

Music a wishlist has downloaded is not downloaded again.

## Wrong downloads

**Wrong download** in an item's menu puts the item back to waiting, then searches for it and downloads it again without the peer the download came from. The peer stays excluded for that item. You can delete the downloaded files at the same time.

For a song or album of a playlist, file or artist, the peer is excluded for that one new download only.

## From the command line

`sockseek wishlist` manages wishlists on a running daemon; see `sockseek --help wishlist`.
