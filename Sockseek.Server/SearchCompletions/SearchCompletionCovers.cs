using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Caching.Memory;

namespace Sockseek.Server.SearchCompletions;

/// <summary>What the index knows about where an album's cover is.</summary>
/// <param name="Deezer">The album on Deezer, when MusicBrainz links it.</param>
/// <param name="Archive">The front image in the Cover Art Archive, as release/image, when it has one.</param>
public sealed record SearchCompletionCoverHints(long? Deezer, string? Archive, string Artist, string Title);

public sealed record SearchCompletionCover(byte[] Bytes, string ContentType);

/// <summary>
/// Album covers and artist pictures for suggestions, fetched by the daemon so the browser only talks to it.
/// Deezer's images arrive in a fraction of a second: an album by the album MusicBrainz links, else by a search
/// whose artist and title must match; an artist only by the artist MusicBrainz links, as names collide.
/// Otherwise an album's cover comes from the Cover Art Archive, through Lidarr's image cache, and an artist's
/// picture from fanart.tv, found through Lidarr's metadata by the artist's MBID.
/// </summary>
public sealed partial class SearchCompletionCovers(ILogger<SearchCompletionCovers> logger)
{
    private const int MaximumCoverBytes = 512 * 1024;
    private static readonly TimeSpan WarningInterval = TimeSpan.FromMinutes(10);
    private readonly HttpClient http = CreateClient();
    private readonly MemoryCache covers = new(new MemoryCacheOptions { SizeLimit = 32L * 1024 * 1024 });
    // Deezer allows about 50 requests per 5 seconds per address; keep a margin.
    private readonly SlidingWindowRateLimiter deezerLimit = new(new SlidingWindowRateLimiterOptions
    {
        PermitLimit = 40, Window = TimeSpan.FromSeconds(5), SegmentsPerWindow = 5, QueueLimit = 0,
    });
    private long lastWarningTicks = long.MinValue;

    public Task<SearchCompletionCover?> GetAsync(Guid album, SearchCompletionCoverHints hints, CancellationToken cancellationToken)
        => FirstAsync(album, cancellationToken,
            ("Deezer", async () => await FindDeezerCoverAsync(hints, cancellationToken).ConfigureAwait(false) is { } url
                ? await FetchAsync(url, cancellationToken).ConfigureAwait(false) : null),
            ("The Cover Art Archive", () => ArchiveAsync("https://imagecache.lidarr.audio/v1/caa/", hints.Archive, cancellationToken)),
            ("The Cover Art Archive", () => ArchiveAsync("https://coverartarchive.org/release/", hints.Archive, cancellationToken)));

    /// <summary>An artist's picture, by its Deezer artist, else by its MBID.</summary>
    public Task<SearchCompletionCover?> GetArtistAsync(long? deezer, Guid? artist, CancellationToken cancellationToken)
        => FirstAsync((deezer, artist), cancellationToken,
            ("Deezer", async () => deezer is long id
                && Usable((await AskDeezerAsync<DeezerArtistAnswer>($"artist/{id}", cancellationToken).ConfigureAwait(false))?.PictureMedium) is { } url
                ? await FetchAsync(url, cancellationToken).ConfigureAwait(false) : null),
            ("Lidarr's metadata", async () => artist is Guid id
                && await FindFanartAsync(id, cancellationToken).ConfigureAwait(false) is { } url
                ? await FetchAsync(url, cancellationToken).ConfigureAwait(false) : null));

    // The first source's picture, remembered for a week; none found for a day. An unreachable or busy source is
    // not a missing picture: then a miss is not remembered.
    private async Task<SearchCompletionCover?> FirstAsync(object key, CancellationToken cancellationToken,
        params (string Name, Func<Task<SearchCompletionCover?>> Find)[] sources)
    {
        if (covers.TryGetValue(key, out SearchCompletionCover? cached))
            return cached;
        bool unsure = false;
        SearchCompletionCover? cover = null;
        foreach (var (name, find) in sources)
        {
            try
            {
                if ((cover = await find().ConfigureAwait(false)) is not null)
                    break;
            }
            catch (Exception exception) when (IsUnreachable(exception, cancellationToken))
            {
                unsure = true;
                Degraded($"{name} is unreachable", exception);
            }
        }
        if (cover is null && unsure)
            return null;
        covers.Set(key, cover, new MemoryCacheEntryOptions
        {
            // Each entry also costs its key and bookkeeping, which bounds the count of entries without a picture too.
            Size = (cover?.Bytes.Length ?? 0) + 1024,
            AbsoluteExpirationRelativeToNow = cover is null ? TimeSpan.FromDays(1) : TimeSpan.FromDays(7),
        });
        return cover;
    }

    private Task<SearchCompletionCover?> ArchiveAsync(string origin, string? image, CancellationToken cancellationToken)
        => image is null ? Task.FromResult<SearchCompletionCover?>(null) : FetchAsync($"{origin}{image}-250.jpg", cancellationToken);

    // fanart.tv's small preview of the artist's portrait, which Lidarr's metadata names; the full image is
    // several hundred kilobytes.
    private async Task<string?> FindFanartAsync(Guid artist, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await http.GetAsync($"https://api.lidarr.audio/api/v0.4/artist/{artist}", cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        LidarrArtist? found = await response.Content.ReadFromJsonAsync<LidarrArtist>(cancellationToken).ConfigureAwait(false);
        string? poster = found?.Images?.FirstOrDefault(image => image.CoverType == "Poster")?.RemoteUrl;
        const string full = "https://assets.fanart.tv/fanart/";
        return poster?.StartsWith(full, StringComparison.Ordinal) == true ? $"https://assets.fanart.tv/preview/{poster[full.Length..]}" : null;
    }

    // The 250 pixel cover's address on Deezer, or null when Deezer has none for the album.
    private async Task<string?> FindDeezerCoverAsync(SearchCompletionCoverHints hints, CancellationToken cancellationToken)
    {
        if (hints.Deezer is long id)
            return Usable((await AskDeezerAsync<DeezerAlbum>($"album/{id}", cancellationToken).ConfigureAwait(false))?.CoverMedium);
        // Any compilation of the same name would match.
        if (Key(hints.Artist) == "variousartists")
            return null;
        string artist = ArtistSeparatorRegex().Split(hints.Artist)[0];
        DeezerSearch? found = await AskDeezerAsync<DeezerSearch>(
            $"search/album?q={Uri.EscapeDataString($"{artist} {hints.Title}")}&limit=25", cancellationToken).ConfigureAwait(false);
        List<DeezerAlbum> byArtist = (found?.Data ?? []).Where(album => album.Artist?.Name is { } name
            && (Key(name) == Key(hints.Artist) || Key(name) == Key(artist))).ToList();
        // The same title, else the same title once both drop an edition's label, such as "(Deluxe Edition)".
        DeezerAlbum? match = byArtist.FirstOrDefault(album => Key(album.Title) == Key(hints.Title))
            ?? byArtist.FirstOrDefault(album => Key(Bare(album.Title)) == Key(Bare(hints.Title)));
        return Usable(match?.CoverMedium);
    }

    private async Task<T?> AskDeezerAsync<T>(string path, CancellationToken cancellationToken) where T : DeezerAnswer
    {
        using RateLimitLease lease = deezerLimit.AttemptAcquire();
        if (!lease.IsAcquired)
            throw new HttpRequestException("Deezer's request limit is reached");
        T? answer = await http.GetFromJsonAsync<T>($"https://api.deezer.com/{path}", cancellationToken).ConfigureAwait(false);
        // Deezer reports a missing album, but also its quota, as an error in the answer.
        return answer?.Error switch
        {
            null => answer,
            { Code: 800 } => null,
            { Message: var message } => throw new HttpRequestException($"Deezer: {message}"),
        };
    }

    // Deezer leaves the image's id out of the address when an album or artist has none.
    private static string? Usable(string? url) => url is null || url.Contains("/cover//", StringComparison.Ordinal)
        || url.Contains("/artist//", StringComparison.Ordinal) ? null : url;

    private async Task<SearchCompletionCover?> FetchAsync(string url, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        string? type = response.Content.Headers.ContentType?.MediaType;
        if (!response.IsSuccessStatusCode || type?.StartsWith("image/", StringComparison.Ordinal) != true
            || response.Content.Headers.ContentLength > MaximumCoverBytes)
            return null;
        byte[] bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        return bytes.Length <= MaximumCoverBytes ? new(bytes, type) : null;
    }

    // An edition's label at the end of a title; a remix or live recording is a different release.
    private static string Bare(string title)
    {
        while (TrailingLabelRegex().Match(title) is { Success: true } label
            && label.Index > 0 && !DistinctReleaseRegex().IsMatch(label.Value))
            title = title[..label.Index];
        return title;
    }

    private static string Key(string text) => SearchCompletionService.WithoutThe(SearchCompletionService.Key(text));

    private static bool IsUnreachable(Exception exception, CancellationToken cancellationToken)
        => !cancellationToken.IsCancellationRequested
            && exception is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException;

    private void Degraded(string reason, Exception exception)
    {
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref lastWarningTicks);
        if (last != long.MinValue && now - last < WarningInterval.TotalMilliseconds)
            return;
        if (Interlocked.CompareExchange(ref lastWarningTicks, now, last) == last)
            SearchCompletionLogMessages.Unavailable(logger, reason, exception);
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Sockseek");
        return client;
    }

    [GeneratedRegex(@"\s*(\([^)]*\)|\[[^\]]*\]|\s-\s.*)$")]
    private static partial Regex TrailingLabelRegex();

    [GeneratedRegex(@"\b(re-?mix|mix|live|acoustic|instrumental|karaoke|demo)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DistinctReleaseRegex();

    [GeneratedRegex(@"\s+(?:&|and|feat\.?|ft\.?|featuring|x|vs\.?|with)\s+|,\s*|\s*/\s*", RegexOptions.IgnoreCase)]
    private static partial Regex ArtistSeparatorRegex();

    private abstract record DeezerAnswer(DeezerError? Error);
    private sealed record DeezerError(int Code, string? Message);
    private sealed record DeezerArtist(string? Name);
    private sealed record DeezerAlbum(string Title, DeezerArtist? Artist,
        [property: JsonPropertyName("cover_medium")] string? CoverMedium, DeezerError? Error) : DeezerAnswer(Error);
    private sealed record DeezerSearch(List<DeezerAlbum>? Data, DeezerError? Error) : DeezerAnswer(Error);
    private sealed record DeezerArtistAnswer([property: JsonPropertyName("picture_medium")] string? PictureMedium, DeezerError? Error)
        : DeezerAnswer(Error);
    private sealed record LidarrArtist(List<LidarrImage>? Images);
    private sealed record LidarrImage(string? CoverType, string? RemoteUrl);
}
