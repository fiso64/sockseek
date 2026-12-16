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

A song or album search can be put on a wishlist from its results, with **Wishlist**. It keeps the conditions of the search.

## When items are searched for

A new item is searched for at once, unless **Search on add** is off. After that, Sockseek searches for one item per interval, taking the items of all wishlists with **Run automatically** on in turn. The Soulseek server sets the interval, usually around 12 minutes, so 100 waiting items take about 20 hours per pass.

**Run now** runs every item still wanted and reads playlists and files again. A wishlist with **Run automatically** off is searched only this way.

Music a wishlist has downloaded is not downloaded again. When a playlist is read again, only its new songs are downloaded.

## Wrong downloads

**Wrong download** in an item's menu puts the item back to waiting, then searches for it and downloads it again without the peer the download came from. The peer stays excluded for that item. You can delete the downloaded files at the same time.

For a song of a playlist, it is under **Run again** on the song's page. The peer is excluded for that one new download only.

## From the command line

`sockseek wishlist` manages wishlists on a running daemon; see `sockseek --help wishlist`.
