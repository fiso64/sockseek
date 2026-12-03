using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Caching.Memory;
using Sockseek.Api;

namespace Sockseek.Server.SearchCompletions;

/// <summary>
/// Album and track suggestions from Deezer's public search, asked by the daemon
/// so browsers never contact Deezer. Best effort: a failure or Deezer's rate limit
/// yields no suggestions, never an error for the search bar.
/// </summary>
public sealed partial class SearchCompletionService : IDisposable
{
    internal const int Limit = 8;
    // Raw rows asked per page: editions repeat, so twice the rows shown.
    private const int PageSize = Limit * 2;
    private static readonly Uri DeezerApi = new("https://api.deezer.com/");
    private const string CoverBase = "https://cdn-images.dzcdn.net/images/cover/";
    private const int MaximumCoverBytes = 256 * 1024;
    private static readonly TimeSpan WarningInterval = TimeSpan.FromMinutes(10);

    private readonly HttpClient http;
    private readonly ILogger<SearchCompletionService> logger;
    // Typed prefixes repeat across users and sessions; covers repeat across queries.
    private readonly MemoryCache results = new(new MemoryCacheOptions { SizeLimit = 4_096 });
    private readonly MemoryCache covers = new(new MemoryCacheOptions { SizeLimit = 16L * 1024 * 1024 });
    // Deezer allows about 50 requests per 5 seconds per address; keep a margin.
    private readonly SlidingWindowRateLimiter limiter = new(new SlidingWindowRateLimiterOptions
    {
        PermitLimit = 40, Window = TimeSpan.FromSeconds(5), SegmentsPerWindow = 5, QueueLimit = 0,
    });
    private long lastWarningTicks = long.MinValue;

    public SearchCompletionService(ILogger<SearchCompletionService> logger, HttpMessageHandler? handler = null)
    {
        this.logger = logger;
        http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.Timeout = TimeSpan.FromSeconds(4);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Sockseek");
    }

    private static readonly SearchCompletionPageDto Empty = new([], null);

    /// <summary>One page of suggestions; <paramref name="offset"/> is a previous page's next offset.</summary>
    public async Task<SearchCompletionPageDto> CompleteAsync(
        bool tracks, string query, int offset, CancellationToken cancellationToken)
    {
        query = query.Trim();
        if (query.Length < 2 || offset < 0)
            return Empty;
        string key = $"{(tracks ? 't' : 'a')}:{offset}:{query.ToLowerInvariant()}";
        if (results.TryGetValue(key, out SearchCompletionPageDto? cached))
            return cached!;
        using RateLimitLease lease = limiter.AttemptAcquire();
        if (!lease.IsAcquired)
            return Empty;

        SearchCompletionPageDto found;
        try
        {
            var uri = new Uri(DeezerApi,
                $"search/{(tracks ? "track" : "album")}?index={offset}&limit={PageSize}&q={Uri.EscapeDataString(query)}");
            using HttpResponseMessage response = await http.GetAsync(uri, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using JsonDocument document = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
            // Deezer reports its errors, including its rate limit, in a 200 response.
            if (document.RootElement.TryGetProperty("error", out JsonElement error))
                throw new HttpRequestException($"Deezer error: {error}");
            // Deezer pages count its raw rows, including editions shown once here.
            found = new(Parse(document.RootElement, tracks),
                document.RootElement.TryGetProperty("next", out _) ? offset + PageSize : null);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && exception is HttpRequestException or JsonException or OperationCanceledException)
        {
            Degraded(exception);
            return Empty;
        }
        results.Set(key, found, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromDays(1) });
        return found;
    }

    /// <summary>A suggestion's cover, by Deezer's image id; never an arbitrary address.</summary>
    public async Task<byte[]?> GetCoverAsync(string id, CancellationToken cancellationToken)
    {
        if (!CoverId().IsMatch(id))
            return null;
        if (covers.TryGetValue(id, out byte[]? cached))
            return cached;
        byte[] bytes;
        try
        {
            using HttpResponseMessage response = await http.GetAsync(
                $"{CoverBase}{id}/112x112-000000-80-0-0.jpg", HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaximumCoverBytes)
                return null;
            bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (bytes.Length > MaximumCoverBytes)
                return null;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && exception is HttpRequestException or OperationCanceledException)
        {
            Degraded(exception);
            return null;
        }
        covers.Set(id, bytes, new MemoryCacheEntryOptions { Size = bytes.Length, AbsoluteExpirationRelativeToNow = TimeSpan.FromDays(7) });
        return bytes;
    }

    internal static IReadOnlyList<SearchCompletionDto> Parse(JsonElement root, bool tracks)
    {
        var found = new List<SearchCompletionDto>(Limit);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!root.TryGetProperty("data", out JsonElement items) || items.ValueKind != JsonValueKind.Array)
            return found;
        foreach (JsonElement item in items.EnumerateArray())
        {
            string? title = Text(item, "title");
            string? artist = item.TryGetProperty("artist", out JsonElement by) ? Text(by, "name") : null;
            // Deezer lists a release once per edition, such as explicit and clean.
            if (title is null || artist is null || !seen.Add($"{artist}\n{title}"))
                continue;
            JsonElement owner = tracks && item.TryGetProperty("album", out JsonElement album) ? album : item;
            string? cover = Text(owner, "md5_image");
            found.Add(new(title, artist,
                cover is not null && CoverId().IsMatch(cover) ? $"/api/search-completions/covers/{cover}" : null,
                tracks ? null : Count(item, "nb_tracks"),
                tracks ? Count(item, "duration") : null));
            if (found.Count == Limit)
                break;
        }
        return found;

        static int? Count(JsonElement element, string name)
            => element.TryGetProperty(name, out JsonElement value) && value.TryGetInt32(out int count) && count > 0 ? count : null;

        static string? Text(JsonElement element, string name)
            => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value)
               && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;
    }

    private void Degraded(Exception exception)
    {
        SearchCompletionLogMessages.Failed(logger, exception);
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref lastWarningTicks);
        if (last != long.MinValue && now - last < WarningInterval.TotalMilliseconds)
            return;
        if (Interlocked.CompareExchange(ref lastWarningTicks, now, last) == last)
            SearchCompletionLogMessages.Degraded(logger, exception.Message);
    }

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex CoverId();

    public void Dispose()
    {
        http.Dispose();
        results.Dispose();
        covers.Dispose();
        limiter.Dispose();
    }
}

internal static partial class SearchCompletionLogMessages
{
    [LoggerMessage(Level = LogLevel.Debug, Message = "Search completion request to Deezer failed")]
    public static partial void Failed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Search completions from Deezer are failing: {Reason}")]
    public static partial void Degraded(ILogger logger, string reason);
}
