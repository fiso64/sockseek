using System.Net;
using System.Text.Json;

namespace Sockseek.Server.Lidarr;

internal sealed record LidarrArtist(int Id, string ArtistName);
internal sealed record LidarrEdition(int Id, int TrackCount, bool Monitored);
internal sealed record LidarrAlbum(int Id, int ArtistId, string Title, string? Disambiguation, DateTimeOffset? ReleaseDate,
    bool Monitored, bool AnyReleaseOk, List<LidarrEdition>? Releases, LidarrArtist? Artist)
{
    /// <summary>The editions Lidarr accepts: any, unless it was told to keep to one.</summary>
    public IEnumerable<LidarrEdition> Editions => (Releases ?? []).Where(edition => AnyReleaseOk || edition.Monitored);
}
internal sealed record LidarrTrack(int Id, string Title, int AbsoluteTrackNumber, int MediumNumber, int Duration);
internal sealed record LidarrQueueItem(string? DownloadId, int? AlbumId, string? OutputPath, string? TrackedDownloadState);
internal sealed record LidarrTags(string? Title, int[]? TrackNumbers, TimeSpan Duration);
internal sealed record LidarrRejection(string Reason);
internal sealed record LidarrFile(string Path, JsonElement Quality, LidarrTags? AudioTags, List<LidarrRejection>? Rejections);
internal sealed record LidarrNamed(string Name);
internal sealed record LidarrParsedQuality(LidarrNamed Quality);
internal sealed record LidarrParsedAlbum(string? AlbumTitle, LidarrParsedQuality? Quality);
internal sealed record LidarrParse(LidarrParsedAlbum? ParsedAlbumInfo, List<LidarrAlbum>? Albums);
internal sealed record LidarrField(string Name, JsonElement Value);
/// <summary>An indexer or download client set up in Lidarr.</summary>
internal sealed record LidarrProvider(int Id, string Name, List<LidarrField>? Fields)
{
    public string? Text(string field) => Fields?.FirstOrDefault(candidate => candidate.Name == field) is { Value.ValueKind: JsonValueKind.String } found
        ? found.Value.GetString() : null;
}
internal sealed record LidarrPushed(bool Approved, List<string>? Rejections);
internal sealed record LidarrPage<T>(List<T> Records);

/// <summary>Lidarr could not be asked, or refused; the message is for the operator.</summary>
public sealed class LidarrException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The part of Lidarr's API this server uses.</summary>
internal sealed class LidarrClient(HttpClient http, LidarrOptions options, Action? failed)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<List<LidarrArtist>> GetArtistsAsync(CancellationToken ct) => GetAsync<List<LidarrArtist>>("artist", ct);
    public Task<LidarrAlbum> GetAlbumAsync(int id, CancellationToken ct) => GetAsync<LidarrAlbum>($"album/{id}", ct);
    public Task<List<LidarrAlbum>> GetAlbumsAsync(int artistId, CancellationToken ct)
        => GetAsync<List<LidarrAlbum>>($"album?artistId={artistId}&includeAllArtistAlbums=true", ct);
    public Task<List<LidarrTrack>> GetTracksAsync(int albumId, int editionId, CancellationToken ct)
        => GetAsync<List<LidarrTrack>>($"track?albumId={albumId}&albumReleaseId={editionId}", ct);
    public Task<List<LidarrProvider>> GetIndexersAsync(CancellationToken ct) => GetAsync<List<LidarrProvider>>("indexer", ct);
    public Task<List<LidarrProvider>> GetDownloadClientsAsync(CancellationToken ct) => GetAsync<List<LidarrProvider>>("downloadclient", ct);
    public Task<LidarrParse> ParseAsync(string title, CancellationToken ct)
        => GetAsync<LidarrParse>($"parse?title={Uri.EscapeDataString(title)}", ct);

    /// <summary>The monitored albums Lidarr is missing, and those it has below the quality it was asked for.</summary>
    public async Task<List<LidarrAlbum>> GetWantedAsync(CancellationToken ct)
        => [.. await GetAllAsync<LidarrAlbum>("wanted/missing?includeArtist=true", ct),
            .. await GetAllAsync<LidarrAlbum>("wanted/cutoff?includeArtist=true", ct)];

    public Task<List<LidarrQueueItem>> GetQueueAsync(CancellationToken ct) => GetAllAsync<LidarrQueueItem>("queue?includeUnknownArtistItems=true", ct);

    public Task<List<LidarrFile>> GetImportFilesAsync(string folder, string downloadId, CancellationToken ct)
        => GetAsync<List<LidarrFile>>($"manualimport?folder={Uri.EscapeDataString(folder)}&downloadId={Uri.EscapeDataString(downloadId)}&filterExistingFiles=false", ct);

    /// <summary>Imports these files as these tracks, whatever Lidarr made of them itself.</summary>
    public Task ImportAsync(LidarrAlbum album, int editionId, string downloadId,
        IEnumerable<(LidarrFile File, LidarrTrack Track)> files, CancellationToken ct)
        => SendAsync<JsonElement>("command", new
        {
            name = "ManualImport", importMode = "auto", replaceExistingFiles = false,
            files = files.Select(match => new
            {
                path = match.File.Path, artistId = album.ArtistId, albumId = album.Id, albumReleaseId = editionId,
                trackIds = new[] { match.Track.Id }, quality = match.File.Quality, indexerFlags = 0, downloadId,
                disableReleaseSwitching = false,
            }).ToArray(),
        }, ct);

    /// <summary>Offers a release without being asked; Lidarr downloads it when its own rules allow.</summary>
    public Task<LidarrPushed> PushAsync(string title, string downloadUrl, long size, DateTimeOffset publishDate, string indexer, CancellationToken ct)
        => SendAsync<LidarrPushed>("release/push", new
        {
            title, downloadUrl, size, indexer, protocol = "usenet", downloadProtocol = "usenet", publishDate,
        }, ct);

    private async Task<List<T>> GetAllAsync<T>(string path, CancellationToken ct)
    {
        const int size = 1000;
        var all = new List<T>();
        for (int page = 1; ; page++)
        {
            var records = (await GetAsync<LidarrPage<T>>($"{path}&page={page}&pageSize={size}", ct).ConfigureAwait(false)).Records;
            all.AddRange(records);
            if (records.Count < size) return all;
        }
    }

    private Task<T> GetAsync<T>(string path, CancellationToken ct) => RequestAsync<T>(new(HttpMethod.Get, Address(path)), ct);

    private Task<T> SendAsync<T>(string path, object body, CancellationToken ct)
        => RequestAsync<T>(new(HttpMethod.Post, Address(path)) { Content = JsonContent.Create(body, options: Json) }, ct);

    private string Address(string path) => $"{options.Url!.TrimEnd('/')}/api/v1/{path}";

    private async Task<T> RequestAsync<T>(HttpRequestMessage request, CancellationToken ct)
    {
        using (request)
        {
            request.Headers.TryAddWithoutValidation("X-Api-Key", options.ApiKey);
            try
            {
                using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    throw Failed("Lidarr refused the API key.");
                if (!response.IsSuccessStatusCode)
                    throw Failed($"Lidarr answered {request.RequestUri!.AbsolutePath} with {(int)response.StatusCode} {response.ReasonPhrase}.");
                return await response.Content.ReadFromJsonAsync<T>(Json, ct).ConfigureAwait(false)
                    ?? throw Failed("Lidarr gave an empty answer.");
            }
            catch (HttpRequestException exception) { throw Failed($"Lidarr cannot be reached: {exception.Message}", exception); }
            catch (JsonException exception) { throw Failed("The address answered, but not as Lidarr does.", exception); }
            catch (OperationCanceledException exception) when (!ct.IsCancellationRequested)
            {
                throw Failed("Lidarr took too long to answer.", exception);
            }
        }

        LidarrException Failed(string message, Exception? inner = null)
        {
            failed?.Invoke();
            return new(message, inner);
        }
    }
}
