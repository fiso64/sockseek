using System.Buffers.Text;
using System.Diagnostics;
using System.Text.Json;
using Sockseek.Api;
using Sockseek.Core;
using Sockseek.Persistence.Lidarr;
using Sockseek.Server.Persistence;
using Sockseek.Server.Planning;
using Sockseek.Server.Wishlists;

namespace Sockseek.Server.Lidarr;

/// <summary>An album folder offered to Lidarr: the title it sees, and what it takes to download it.</summary>
/// <param name="AlbumId">Lidarr's album.</param>
/// <param name="Album">The album as searched for on Soulseek.</param>
public sealed record LidarrOffer(int AlbumId, string Title, string Artist, string Album, string Quality, int TrackCount, long Size)
{
    /// <summary>The offer as it travels through Lidarr, which gives it back to download it.</summary>
    public string Encode() => Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(this));

    public static LidarrOffer Of(StoredLidarrDownload download) => JsonSerializer.Deserialize<LidarrOffer>(download.OfferJson)!;

    public static LidarrOffer Decode(string text)
    {
        try { return JsonSerializer.Deserialize<LidarrOffer>(Base64Url.DecodeFromChars(text))!; }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            throw new ArgumentException("This is not an offer of this server.", exception);
        }
    }
}

/// <summary>
/// Finds albums for Lidarr: those it searches for, as at any indexer, and one it misses whenever the
/// wishlists give up their turn. Lidarr decides what becomes of an offer.
/// </summary>
public sealed class LidarrSearches(LidarrConnection connection, JobSubmissions submissions, JobReadService jobs,
    SearchViewCoordinator searchViews, DaemonRuntime runtime, IHostApplicationLifetime lifetime,
    ILogger<LidarrSearches> logger) : IScheduledSearches
{
    // Lidarr gives up after 100 seconds, and then leaves the indexer alone for a while.
    private static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(80);

    private readonly CancellationToken stopping = lifetime.ApplicationStopping;
    private readonly Lock gate = new();
    // An album is searched for once at a time, whoever asks.
    private readonly Dictionary<int, Task<List<Found>>> searches = [];

    /// <param name="Searchable">Whether Lidarr takes the title as an answer to a search. It is stricter there.</param>
    private sealed record Found(LidarrOffer Offer, bool Searchable);

    /// <summary>
    /// When what is offered now was published. Lidarr refuses a release that failed by its title and this date:
    /// with a new one each time it would download a failing album over and over, and with a fixed one never again.
    /// </summary>
    internal static DateTimeOffset PublishedAt => new(DateTime.UtcNow.Date, TimeSpan.Zero);

    /// <summary>
    /// What can be downloaded of an album Lidarr searches for. What is found too late to answer with, or
    /// under a title Lidarr does not take as an answer, is pushed to it afterwards.
    /// </summary>
    public async Task<IReadOnlyList<LidarrOffer>> FindAsync(string artist, string album, int? year, CancellationToken ct)
    {
        RequireSoulseek();
        var client = connection.Client;
        LidarrAlbum? wanted = null;
        foreach (var candidate in (await client.GetArtistsAsync(ct)).Where(candidate => LidarrMatching.SameArtist(artist, candidate.ArtistName)))
        {
            wanted = (await client.GetAlbumsAsync(candidate.Id, ct)).Where(known => LidarrMatching.SameAlbum(album, known))
                .OrderByDescending(known => year != null && known.ReleaseDate?.Year == year).ThenByDescending(known => known.Monitored)
                .Select(known => known with { Artist = candidate }).FirstOrDefault();
            if (wanted != null) break;
        }
        if (wanted == null)
        {
            logger.LogDebug("Lidarr searched for an album it does not list");
            return [];
        }
        var search = SearchAsync(wanted, scheduled: false);
        try
        {
            var found = await search.WaitAsync(AnswerWithin, ct);
            InBackground(() => PushAsync(found.Where(one => !one.Searchable)), wanted.Id);
            return [.. found.Where(one => one.Searchable).Select(one => one.Offer)];
        }
        catch (TimeoutException)
        {
            logger.LogDebug("The search for Lidarr album {AlbumId} goes on after Lidarr's time limit", wanted.Id);
            InBackground(async () => await PushAsync(await search), wanted.Id);
            return [];
        }
    }

    /// <summary>
    /// Lidarr searches for a whole artist by name alone and expects discographies. Each album it wants of the
    /// artist is searched for here instead, one after the other, and pushed to it.
    /// </summary>
    public async Task FindWantedAsync(string artist, CancellationToken ct)
    {
        RequireSoulseek();
        var client = connection.Client;
        var artists = (await client.GetArtistsAsync(ct)).Where(known => LidarrMatching.SameArtist(artist, known.ArtistName))
            .Select(known => known.Id).ToHashSet();
        if (artists.Count == 0) return;
        var wanted = (await GetWantedAsync(client, ct)).Where(album => artists.Contains(album.ArtistId)).ToList();
        _ = Task.Run(async () =>
        {
            foreach (var album in wanted) await SearchAndPushAsync(album, scheduled: false);
        }, CancellationToken.None);
    }

    private void RequireSoulseek()
    {
        if (runtime.SoulseekSession?.IsConnectedAndLoggedIn != true) throw new LidarrException("Sockseek is not connected to Soulseek.");
    }

    private async Task<IEnumerable<LidarrAlbum>> GetWantedAsync(LidarrClient client, CancellationToken ct)
    {
        var wanted = await client.GetWantedAsync(ct);
        var downloading = (await connection.Store.ReadDownloadsAsync(ct)).Select(row => LidarrOffer.Of(row).AlbumId).ToHashSet();
        return wanted.Where(album => !downloading.Contains(album.Id));
    }

    /// <summary>The wanted album that has waited longest for a search. Null when there is none, or Lidarr cannot say.</summary>
    public async Task<Action?> NextAsync(CancellationToken ct)
    {
        if (!connection.IsConfigured) return null;
        try
        {
            var client = connection.Client;
            var wanted = await GetWantedAsync(client, ct);
            var checks = await connection.Store.ReadChecksAsync(ct);
            lock (gate) wanted = wanted.Where(album => !searches.ContainsKey(album.Id)).ToList();
            return wanted.MinBy(album => checks.GetValueOrDefault(album.Id)) is { } next
                // A turn is not spent on finds that could not be pushed.
                && await connection.FindIndexerAsync(client, ct) != null
                ? () => _ = Task.Run(() => SearchAndPushAsync(next, scheduled: true), CancellationToken.None) : null;
        }
        catch (LidarrException exception)
        {
            logger.LogDebug(exception, "Lidarr could not be asked what it misses");
            return null;
        }
    }

    private Task SearchAndPushAsync(LidarrAlbum album, bool scheduled)
        => TryAsync(async () => await PushAsync(await SearchAsync(album, scheduled)), album.Id);

    private void InBackground(Func<Task> work, int albumId) => _ = Task.Run(() => TryAsync(work, albumId), CancellationToken.None);

    private async Task TryAsync(Func<Task> work, int albumId)
    {
        try { await work(); }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Lidarr album {AlbumId} could not be searched for and offered", albumId);
        }
    }

    private Task<List<Found>> SearchAsync(LidarrAlbum album, bool scheduled)
    {
        lock (gate)
        {
            if (searches.TryGetValue(album.Id, out var running)) return running;
            return searches[album.Id] = Task.Run(async () =>
            {
                try { return await SearchOnceAsync(album, scheduled, stopping); }
                finally { lock (gate) searches.Remove(album.Id); }
            }, CancellationToken.None);
        }
    }

    private async Task<List<Found>> SearchOnceAsync(LidarrAlbum album, bool scheduled, CancellationToken ct)
    {
        long started = Stopwatch.GetTimestamp();
        // Recorded first: an album that cannot be searched for must not hold up the others.
        await connection.Store.SaveCheckAsync(album.Id, DateTimeOffset.UtcNow, ct);
        var client = connection.Client;
        string artist = album.Artist!.ArtistName;
        // Of several albums with one title (Weezer), what tells them apart is what folders are named after.
        string name = !string.IsNullOrWhiteSpace(album.Disambiguation)
            && (await client.GetAlbumsAsync(album.ArtistId, ct)).Any(other => other.Id != album.Id
                && LidarrMatching.Clean(other.Title) == LidarrMatching.Clean(album.Title)) ? album.Disambiguation : album.Title;
        var counts = album.Editions.Select(edition => edition.TrackCount).ToHashSet();
        var job = await submissions.SubmitJobAsync(new AlbumSearchJobDraftDto(LidarrMatching.Query(artist, name)), new SubmissionOptionsDto(
            DownloadSettings: new(Search: new(NecessaryCond: LidarrQuality.AnyQuality, StrictAlbumQuality: false,
                NecessaryFolderCond: new(ClearMinTrackCount: true, ClearMaxTrackCount: true)))), ct: ct, prepare: run =>
        {
            run.UseWishlistSearch = scheduled;
            run.Unlisted = true;
            run.SourceInputType = InputType.Lidarr;
        });
        var found = new List<Found>();
        int folders = 0;
        try
        {
            if (await jobs.WaitForEndAsync(job.JobId, ct) is { Lifecycle.TerminalOutcome: JobTerminalOutcome.Succeeded })
            {
                var best = new Dictionary<LidarrQuality, SearchViewDirectoryDto>();
                await foreach (var (folder, files) in ReadFoldersAsync(job.JobId, ct))
                {
                    folders++;
                    if (folder.Visibility == ShareVisibility.Public && counts.Contains((int)folder.AudioFileCount)
                        && LidarrQuality.Of([.. files]) is { } quality) best.TryAdd(quality, folder);
                }
                foreach (var quality in LidarrQuality.All)
                    if (best.TryGetValue(quality, out var folder)
                        && await TitleAsync(client, artist, album, quality, ct) is { } title)
                        found.Add(new(new(album.Id, title.Text, artist, name, quality.Name, (int)folder.AudioFileCount,
                            folder.RetrievedBytes ?? folder.PublicMatchingBytes), title.Searchable));
            }
        }
        finally
        {
            try { await jobs.DeleteSubmissionAsync(job.Display.SubmissionId!.Value, CancellationToken.None); }
            catch (Exception exception) { logger.LogDebug(exception, "Search {JobId} for Lidarr was left in the history", job.JobId); }
        }
        logger.LogInformation("Searched for Lidarr album {AlbumId} ({Check}): {FolderCount} folders, {OfferCount} offers in {DurationMs} ms",
            album.Id, scheduled ? "scheduled" : "requested", folders, found.Count, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return found;
    }

    /// <summary>A title Lidarr reads as this album and this quality; one it also takes as an answer to a search if there is one.</summary>
    private async Task<(string Text, bool Searchable)?> TitleAsync(LidarrClient client, string artist, LidarrAlbum album,
        LidarrQuality quality, CancellationToken ct)
    {
        string? pushable = null;
        foreach (string title in LidarrMatching.Titles(artist, album, quality.Name))
        {
            var parsed = await client.ParseAsync(title, ct);
            if (parsed is not { Albums: [var read], ParsedAlbumInfo: { } info } || read.Id != album.Id
                || info.Quality?.Quality.Name is null or "Unknown") continue;
            if (LidarrMatching.IsAnswer(info.AlbumTitle ?? "", album.Title)) return (title, true);
            pushable ??= title;
        }
        if (pushable == null) logger.LogDebug("No title names album {AlbumId} to Lidarr", album.Id);
        return pushable == null ? null : (pushable, false);
    }

    /// <summary>The folders a search found, each with its audio files, read only when looked at.</summary>
    private async IAsyncEnumerable<(SearchViewDirectoryDto Folder, IEnumerable<FileMetadataDto> Files)> ReadFoldersAsync(Guid jobId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        if (await searchViews.CreateCompleteAsync(jobId, ct) is not { } view) yield break;
        try
        {
            string? cursor = null;
            do
            {
                if (searchViews.GetDirectories(view.ViewId, view.Revision, cursor, ServerProtocol.DefaultPageSize, cancellationToken: ct)
                    is not { } page) yield break;
                foreach (var folder in page.Items) yield return (folder, ReadFiles(folder.Ref.Ref));
                cursor = page.NextCursor;
            } while (cursor != null);
        }
        finally { searchViews.Release(view.ViewId); }

        IEnumerable<FileMetadataDto> ReadFiles(string folder)
        {
            string? cursor = null;
            do
            {
                var page = searchViews.GetDirectoryFiles(view.ViewId, folder, view.Revision, cursor, ServerProtocol.DefaultPageSize, ct);
                foreach (var item in page?.Items ?? [])
                    if (Utils.IsMusicFile(item.File.RemoteFilename)) yield return item.File.File;
                cursor = page?.NextCursor;
            } while (cursor != null);
        }
    }

    private async Task PushAsync(IEnumerable<Found> found)
    {
        var offers = found.Select(one => one.Offer).ToList();
        if (offers.Count == 0) return;
        var client = connection.Client;
        if (await connection.FindIndexerAsync(client, stopping) is not var (name, baseUrl)) return;
        foreach (var offer in offers)
        {
            var answer = await client.PushAsync(offer.Title, LidarrEndpoints.DownloadUrl(baseUrl, offer, connection.ApiKey),
                offer.Size, PublishedAt, name, stopping);
            logger.LogInformation("Offered {Quality} of Lidarr album {AlbumId}: {Outcome}", offer.Quality, offer.AlbumId,
                answer.Approved ? "accepted" : string.Join("; ", answer.Rejections ?? []));
        }
    }
}
