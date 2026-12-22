<!-- Maintainer note: Keep this document concise. Update existing content only when it is inaccurate; avoid adding implementation details or change history. -->

# API

The daemon has an HTTP API for searching, downloading, browsing users, sharing, chat and settings. The web interface and the remote CLI use the same API.

<!--
Maintainers: this page covers how to connect, what stays stable, and a few
worked examples. Leave endpoint lists, fields and feature behavior to the
OpenAPI document and the rest of the manual. Use only stable endpoints in the
examples; Sockseek.Server/ApiDocument.cs lists them.

Add a sentence only if most clients would go wrong without it. Leave out edge
cases, single enum values and error codes, and anything a name or a response
already tells. If a client does need such a detail, put it in the description of
that endpoint or field, which the OpenAPI document shows.
-->

## Connect

Create an [API key](../using-sockseek/daemon.md#remote-cli) and send it in the `X-API-Key` header:

```sh
curl http://localhost:5030/api/server/status -H "X-API-Key: $SOCKSEEK_KEY"
```

::: warning
Every API key has full control of the daemon, including its settings and the commands it runs after downloads. Give keys only to programs you trust.
:::

The OpenAPI document lists every endpoint, field and error code. A running daemon serves it at `/api/openapi.json`. The [repository](https://github.com/fiso64/sockseek/blob/master/docs/openapi.json) has the latest development version.

## Stability

Starting with the final 4.0 release, breaking changes to the API only come with a new major version. Other releases can add endpoints, optional request fields, response fields, enum values and error codes.

This covers what a program needs to search, download, follow jobs and transfers, rescan the shares and check the daemon's status. The rest can change in any release:

- Endpoints, parameters and fields marked **Experimental** in the OpenAPI document.
- What online sources such as Spotify and YouTube accept, and which jobs they create.
- The live updates that the web interface and the remote CLI receive over SignalR.

If your program needs one of these to be stable, such as wishlists or settings, [open an issue](https://github.com/fiso64/sockseek/issues).

In your client, ignore response fields and accept enum values that you don't know. Requests are strict: the daemon rejects fields it doesn't know.

## Download an album

Send the album to `POST /api/jobs`, with any settings that should differ from the daemon's:

```json
{
  "job": {
    "kind": "Album",
    "albumQuery": { "artist": "OutKast", "album": "Aquemini" }
  },
  "options": {
    "downloadSettings": {
      "search": {
        "necessaryCond": { "formats": { "replace": ["flac"] } },
        "preferredCond": { "minBitDepth": 24 },
        "necessaryFolderCond": { "minTrackCount": 10 }
      }
    }
  }
}
```

Other kinds of jobs work the same way. `Song` downloads a song, and `Extract` reads songs and albums from a source, such as a CSV file on the daemon's machine.

To choose where the files go, set `outputParentDir` in `options`. A relative path is inside the daemon's download folder, which is `downloadDirectory` in `GET /api/server/status`.

A song or album that was downloaded before is skipped, even if its files have been moved. To download it anyway, set `downloadAgain` to `true` in the job.

## Follow a job

The answer to a submitted job holds its `jobId`.

- `GET /api/jobs/{jobId}?waitForCompletion=true` answers when the job ends, or after 30 seconds. Repeat it until `summary.lifecycle.lifecycleState` is `Terminal`.
- `GET /api/transfers?jobId={jobId}` lists the files of a song or album and their progress.
- `POST /api/jobs/{jobId}/cancel` cancels the job.

When a job has ended, `summary.lifecycle` says how: `terminalOutcome` has the result, and `skipReason` or `failureReason` the cause. `outputPath` is the downloaded file or folder.

An `Extract` job ends when its source has been read. Follow the job in `summary.relationships.resultJobId` for the downloads.

## Search and choose

1. Start the search with `POST /api/jobs`, and wait for it to end:

   ```json
   { "job": { "kind": "AlbumSearch", "albumQuery": { "artist": "OutKast", "album": "Aquemini" } } }
   ```

2. Open a view of the results with `POST /api/jobs/{jobId}/search-views`. The answer holds a `viewId` and a `revision`:

   ```json
   { "kind": "AlbumDirectories" }
   ```

3. Repeat `GET /api/search-views/{viewId}/updates?afterRevision={revision}&waitForChange=true` until `summary.isComplete` is `true`.

4. List the folders with `GET /api/search-views/{viewId}/directories`. The best ones come first.

5. Download a folder with `POST /api/jobs/{jobId}/downloads`, using its `username` and `folderPath`. The answer lists the new jobs:

   ```json
   { "folder": { "username": "peer", "folderPath": "Music\\OutKast\\Aquemini" } }
   ```

For single songs, use a `TrackSearch` job with a `songQuery`, a view of kind `Files`, and `GET /api/search-views/{viewId}/files`. Download with the `username` and `filename` of each file:

```json
{ "files": [{ "username": "peer", "filename": "Music\\OutKast\\Aquemini\\03 Rosa Parks.flac" }] }
```

Both downloads take the same `options` as a submitted job.

## Errors

Every error response has the body `{ "error": "…", "code": "…" }`. Act on `code`. `error` is a message for people, and its wording can change.

## Develop without Soulseek

Create a mock music library from a copy of the repository, and start a daemon that searches and downloads from it:

```sh
python scripts/create_mock_music_library.py -o /tmp/sockseek-fixture

sockseek daemon --no-auth \
  --data-dir /tmp/sockseek-data \
  --mock-files-dir /tmp/sockseek-fixture/mock-library \
  --no-mock-files-read-tags \
  -o /tmp/sockseek-out
```

Add `--mock-files-slow` to see progress.

## .NET client

The repository has a .NET client, [`SockseekApiClient`](https://github.com/fiso64/sockseek/blob/master/Sockseek.Api/Client/SockseekApiClient.cs), and [`SockseekLiveClient`](https://github.com/fiso64/sockseek/blob/master/Sockseek.Api/Client/SockseekLiveClient.cs) for live updates. Use the same version as your daemon.

<!-- Maintainers: list only files that help someone build a client. -->

To see them in use, read [`RemoteCliBackend.cs`](https://github.com/fiso64/sockseek/blob/master/Sockseek.Cli/Backends/RemoteCliBackend.cs), the backend of the remote CLI. The request and response types are in [`Contracts`](https://github.com/fiso64/sockseek/tree/master/Sockseek.Api/Contracts).
