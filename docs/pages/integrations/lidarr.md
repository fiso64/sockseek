# Lidarr

::: warning
The Lidarr integration is experimental.
:::

Sockseek can find and download the albums [Lidarr](https://lidarr.audio) wants. Lidarr decides what it wants and at what quality, and imports it into your library. Sockseek works as its indexer and its download client:

- **Searches and downloads.** Lidarr's searches run on Soulseek. Sockseek offers Lidarr the best folder of each quality, and only folders with the album's number of tracks.
- **Keeps looking.** Sockseek searches again and again for albums Lidarr is missing or has below its quality cutoff, and hands them to Lidarr when they turn up.
- **Helps with imports.** When Lidarr cannot tell which tracks the downloaded files are, Sockseek compares their names, numbers and lengths. If every file is a track of the album, it tells Lidarr. Otherwise the download stays in Lidarr's queue.

This needs Sockseek running as a [server](../using-sockseek/daemon.md).

## Indexer vs. wishlist

Some tools pull the wanted albums from Lidarr, choose and download them by their own rules, and give Lidarr the finished files. Sockseek's Lidarr integration is an indexer instead: it offers Lidarr what it finds, and Lidarr chooses. So Lidarr's quality profiles decide what is downloaded and upgraded, downloads appear in Lidarr's queue and history, and only whole albums that Lidarr knows are downloaded.

To have Sockseek choose by its own [ranking](../downloading/ranking-and-filtering.md), use a [wishlist](../downloading/wishlists.md). It works without Lidarr, and also takes songs, playlists and artists.

## Set up

1. In Sockseek, set `lidarr-url` to Lidarr's address and `lidarr-api-key` to the key from **Settings → General** in Lidarr.

2. Create an API key for Lidarr in Sockseek, under **Settings → API keys** or with `sockseek auth keys create lidarr --scope lidarr`. It only needs the scope **Lidarr**.

3. In Lidarr, under **Settings → Indexers**, add a **Newznab** indexer:

   | Field | Value |
   | --- | --- |
   | URL | `http://<sockseek>:5030/api/lidarr` |
   | API Key | The key from step 2 |

   Leave the other fields as they are.

4. In Lidarr, under **Settings → Download Clients**, add a **SABnzbd** download client. Click the gear icon next to **Test** first, which shows the hidden **Url Base** field:

   | Field | Value |
   | --- | --- |
   | Host | Sockseek's address |
   | Port | Sockseek's port, usually 5030 |
   | Url Base (hidden until you click the gear) | `api/lidarr` |
   | API Key | The key from step 2 |

   Leave the other fields as they are.

5. If you use other Usenet indexers or download clients, open the Newznab indexer again and select the SABnzbd client as its **Download Client**. The gear icon shows this field too.

**System → Status** shows whether the two are connected, and what is missing otherwise.

## Folders and containers

Albums for Lidarr are downloaded to Sockseek's `output-dir`, each into a folder of its own. To use another place for them, set `lidarr-output-dir`. Lidarr must be able to read and write there, under the same path. With Docker, mount the download folder at the same place in both containers, for example `./instance/downloads:/downloads`.

If the paths differ, add a mapping in Lidarr under **Settings → Download Clients → Remote Path Mappings**: **Host** as in the download client, **Remote Path** as Sockseek sees the folder, and **Local Path** as Lidarr sees it.

## When albums are searched for

Searches started in Lidarr run at once. A search for a whole artist searches for each of its wanted albums one after the other; Lidarr reports no results, and what is found appears in its queue.

Besides those, Sockseek searches for one album per interval, taking turns with the items of your [wishlists](../downloading/wishlists.md). The Soulseek server sets the interval, usually around 12 minutes, so 100 wanted albums take about 20 hours per pass, or 40 hours while wishlist items are waiting too.

When a download fails, Lidarr does not take the same album in the same quality again until the next day (UTC).

## Sockseek's own settings

Sockseek's [conditions](../downloading/ranking-and-filtering.md) also apply to what Lidarr is offered, except those on format, quality and number of tracks.

To change other settings for Lidarr's searches and downloads, add a [profile](../using-sockseek/configuration.md#auto-profiles) with the condition `input-type == "lidarr"`:

```ini
[lidarr]
profile-cond = input-type == "lidarr"
max-stale-time = 600000
```

[On-complete actions](../downloading/on-complete.md) also run for Lidarr's albums, before Lidarr imports them. Do not move or rename the files there.

Restarting Sockseek starts unfinished Lidarr downloads again from the beginning.
