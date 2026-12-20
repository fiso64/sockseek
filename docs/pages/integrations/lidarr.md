# Lidarr

::: warning
The Lidarr integration is experimental.
:::

Sockseek can find and download the albums [Lidarr](https://lidarr.audio) wants. Lidarr decides what it wants and at what quality, and imports it into your library. Sockseek works as its indexer and its download client:

- **Searches and downloads.** Lidarr's searches run on Soulseek. Sockseek offers Lidarr the best folder of each quality, and only folders with the album's number of tracks.
- **Keeps looking.** Sockseek searches again and again for albums Lidarr is missing or has below its quality cutoff, and hands them to Lidarr when they turn up.
- **Helps with imports.** When Lidarr cannot tell which tracks the downloaded files are, Sockseek compares their names, numbers and lengths. If every file is a track of the album, it tells Lidarr. Otherwise the download stays in Lidarr's queue.

This needs a running [daemon](../using-sockseek/daemon.md) with its history on.

## Set up

1. In Sockseek, set `lidarr-url` to Lidarr's address and `lidarr-api-key` to the key from **Settings → General** in Lidarr.

2. Create an API key for Lidarr in Sockseek, under **Settings → API keys** or with `sockseek auth keys create lidarr`.

3. In Lidarr, add a **Newznab** indexer:

   | Field | Value |
   | --- | --- |
   | URL | `http://<sockseek>:5030/api/lidarr` |
   | API Path | `/api` |
   | API Key | The key from step 2 |
   | Categories | 3000 |

4. In Lidarr, add a **SABnzbd** download client:

   | Field | Value |
   | --- | --- |
   | Host, Port | Sockseek's address and port |
   | URL Base | `api/lidarr` |
   | API Key | The key from step 2 |
   | Category | `music` |

5. If you use other Usenet indexers or download clients, select this download client in the settings of the Sockseek indexer.

Sockseek's **Status** page shows whether the two are connected, and what is missing otherwise.

## Folders and containers

Sockseek downloads for Lidarr into a `lidarr` folder in its download folder. Lidarr must be able to read and write there, under the same path. With Docker, mount the download folder at the same place in both containers, for example `./instance/downloads:/downloads`.

If the paths differ, add a **Remote Path Mapping** in Lidarr's download client settings. Use the host from the download client, Sockseek's path as the remote path and Lidarr's path as the local path.

## When albums are searched for

Searches started in Lidarr run at once. A search for a whole artist searches for each of its wanted albums one after the other; Lidarr reports no results, and what is found appears in its queue.

Besides those, Sockseek searches for one album per interval, taking turns with the items of your [wishlists](../downloading/wishlists.md). The Soulseek server sets the interval, usually around 12 minutes, so 100 wanted albums take about 20 hours per pass, or 40 hours while wishlist items are waiting too.

When a download fails, Lidarr does not take the same album in the same quality again until the next day (UTC).

## Sockseek's own settings

Sockseek's [conditions](../downloading/ranking-and-filtering.md) also apply to what Lidarr is offered, except those on format, quality and number of tracks.

[On-complete actions](../downloading/on-complete.md) also run for Lidarr's albums, before Lidarr imports them. Do not move or rename the files there.

Restarting Sockseek starts unfinished Lidarr downloads again from the beginning.
