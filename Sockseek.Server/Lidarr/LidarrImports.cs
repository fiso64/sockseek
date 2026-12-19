using System.Collections.Concurrent;

namespace Sockseek.Server.Lidarr;

/// <summary>Helps Lidarr import a finished download when it cannot tell which tracks the files are.</summary>
public sealed class LidarrImports(LidarrConnection connection, IHostApplicationLifetime lifetime, ILogger<LidarrImports> logger)
{
    private readonly CancellationToken stopping = lifetime.ApplicationStopping;
    // True for downloads Lidarr was helped to import, or could not be helped with; false for those to try again.
    private readonly ConcurrentDictionary<Guid, bool> examined = [];
    private int examining;

    /// <summary>
    /// Lidarr asks for its downloads every minute or so; that is when the finished ones it would not import
    /// are looked at, once each.
    /// </summary>
    public void Examine(IEnumerable<LidarrDownload> completed)
    {
        var albums = completed.Where(download => !examined.GetValueOrDefault(download.Id)).ToDictionary(download => download.Id, download => download.Offer.AlbumId);
        if (albums.Count == 0 || !connection.IsConfigured || Interlocked.Exchange(ref examining, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var client = connection.Client;
                foreach (var item in await client.GetQueueAsync(stopping))
                {
                    if (item is not { TrackedDownloadState: "importFailed" or "importBlocked", OutputPath: { } folder, DownloadId: { } downloadId }
                        || !Guid.TryParse(downloadId, out var id) || !albums.TryGetValue(id, out int albumId)) continue;
                    try
                    {
                        await ImportAsync(client, albumId, downloadId, folder, stopping);
                        examined[id] = true;
                    }
                    catch (LidarrException exception)
                    {
                        logger.Log(examined.TryAdd(id, false) ? LogLevel.Warning : LogLevel.Debug, exception,
                            "Lidarr download {DownloadId} could not be examined; it is tried again", id);
                    }
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
            catch (LidarrException exception) { logger.LogDebug(exception, "Lidarr's queue could not be read"); }
            catch (Exception exception) { logger.LogError(exception, "Lidarr's refused imports could not be examined"); }
            finally { Volatile.Write(ref examining, 0); }
        }, CancellationToken.None);
    }

    // What Lidarr says when it cannot tell which tracks the files are. Any other refusal is a rule of its own
    // (free space, not an upgrade) and stands. It words these the same in every language.
    private static readonly string[] Unrecognized =
    [
        "Couldn't find similar album", "Couldn't parse", "Album match is not close enough", "Track match is not close enough",
        "Worst track match", "No tracks matched", "Has unmatched tracks", "Has missing tracks",
    ];

    private async Task ImportAsync(LidarrClient client, int albumId, string downloadId, string folder, CancellationToken ct)
    {
        var files = await client.GetImportFilesAsync(folder, downloadId, ct);
        if (files.SelectMany(file => file.Rejections ?? []).All(refusal => Unrecognized.Any(known => refusal.Reason.StartsWith(known, StringComparison.Ordinal))))
        {
            var album = await client.GetAlbumAsync(albumId, ct);
            foreach (var edition in album.Editions.Where(edition => edition.TrackCount == files.Count).OrderByDescending(edition => edition.Monitored))
            {
                if (LidarrMatching.MatchAll(files, await client.GetTracksAsync(albumId, edition.Id, ct)) is not { } matches) continue;
                await client.ImportAsync(album, edition.Id, downloadId, matches, ct);
                logger.LogInformation("Told Lidarr which tracks the {FileCount} files of download {DownloadId} are", files.Count, downloadId);
                return;
            }
        }
        logger.LogInformation("Lidarr did not import download {DownloadId}; it shows why in its queue", downloadId);
    }

    public void Forget(Guid downloadId) => examined.TryRemove(downloadId, out _);
}
