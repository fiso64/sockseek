using Microsoft.Data.Sqlite;
using Sockseek.Api;
using static Sockseek.Server.SearchCompletions.SearchCompletionText;

namespace Sockseek.Server.SearchCompletions;

/// <summary>
/// Album, track and artist suggestions from a local index built from MusicBrainz and
/// ListenBrainz, so search text never leaves the daemon. Best effort: a missing
/// or unreadable index yields no suggestions, never an error for the search bar.
/// </summary>
/// <remarks>
/// index.db holds artists, albums and the tracks enough people listen to; the optional
/// long-tail.db holds the other tracks, and recent.db what MusicBrainz gained since the two
/// were built, ranked by its artists' listeners. Each table has an FTS5 table whose rowids follow
/// popularity, so the first matches are the best known. A window of them from each file
/// is reordered together by how well the text names the release, then by listeners.
/// </remarks>
/// <param name="indexMissing">Called when the index is gone, so it can be downloaded again.</param>
/// <param name="artists">Names the artists the index files leave without an ID, where the relations are installed.</param>
public sealed class SearchCompletionService(ILogger<SearchCompletionService> logger, string directory, Action? indexMissing = null,
    ArtistIndex? artists = null)
{
    internal const int Limit = 8;
    private const int Window = 100;
    private readonly SearchCompletionWarning warning = new(logger, "Search completions");

    /// <summary>One page of suggestions; <paramref name="offset"/> is a previous page's next offset.</summary>
    /// <param name="query">The text, or with <paramref name="artist"/> only the album's or track's title.</param>
    /// <param name="artist">The artist, when the search names it in a field of its own.</param>
    /// <param name="covers">Whether album suggestions link their covers.</param>
    public async Task<SearchCompletionPageDto> CompleteAsync(SearchCompletionKind kind, string query, string? artist,
        bool covers, int offset, CancellationToken cancellationToken)
    {
        var text = new SearchText(Terms(query), artist is null ? null : Terms(artist));
        if (text.Lookup.Count == 0 || string.Concat(text.Fields.SelectMany(terms => terms).SelectMany(term => term.Words.Count > 0 ? term.Words : term.Spellings)).Length < 2
            // Every page comes from one window per file.
            || offset < 0 || offset >= 2 * Window)
            return new([], null);
        var candidates = new List<(double Score, SearchCompletionDto Item, long? Reference)>(2 * Window);
        string main = Path.Combine(directory, "index.db");
        if (!File.Exists(main))
        {
            warning.Log($"No index at {main}", null);
            indexMissing?.Invoke();
        }
        // The optional long tail holds what too few people listen to for the main index; recent.db the newest releases.
        foreach (string path in new[] { main, Path.Combine(directory, "long-tail.db"), Path.Combine(directory, "recent.db") }.Where(File.Exists))
        {
            try
            {
                await ReadCandidatesAsync(path, kind, text, covers, candidates, cancellationToken).ConfigureAwait(false);
            }
            // A damaged file, or one whose rows do not read as this version expects.
            catch (Exception exception) when (exception is SqliteException or InvalidCastException or FormatException)
            {
                warning.Log($"Unreadable index at {path}", exception);
            }
        }

        // Editions of one release often share their artist and title; show it once.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ranked = candidates
            .Where(candidate => text.Admits(candidate.Item))
            .OrderByDescending(candidate => candidate.Score)
            .Where(candidate => seen.Add($"{candidate.Item.Artist}\n{candidate.Item.Title}\n{candidate.Item.Disambiguation}"))
            .ToList();
        var page = ranked.Skip(offset).Take(Limit).ToList();
        // The standard index keeps few artists' IDs; the relations know them all.
        List<long> unnamed = page.Where(candidate => candidate.Item.Id is null && candidate.Reference is not null)
            .Select(candidate => candidate.Reference!.Value).ToList();
        Dictionary<long, Guid> ids = unnamed.Count > 0 && artists is not null
            ? await artists.IdentifyAsync(unnamed, cancellationToken).ConfigureAwait(false) : [];
        return new(page.Select(candidate => candidate.Reference is { } reference && ids.TryGetValue(reference, out Guid id)
                ? candidate.Item with { Id = id } : candidate.Item).ToList(),
            offset + Limit < ranked.Count ? offset + Limit : null);
    }

    /// <summary>
    /// The words typed: one text, or a title and an artist from fields of their own. Each
    /// field's last word is a prefix once it has two letters; a lone last letter is too short
    /// to look up, so the other words find the candidates and the letter keeps those with a
    /// word in that field that starts with it.
    /// </summary>
    private sealed record SearchText(List<Term> Title, List<Term>? Artist)
    {
        public List<List<Term>> Fields { get; } = Artist is null ? [Title] : [Title, Artist];
        private bool Several => Fields.Sum(terms => terms.Count) > 1;

        public List<string> TitleWords { get; } = Words(Title);

        public List<string>? ArtistWords { get; } = Artist is null ? null : Words(Artist);

        /// <summary>The text typed in the title field, or the one text, folded with its words one space apart.</summary>
        public string Typed { get; } = string.Join(' ', Title.Select(term => term.Text));

        // A stray symbol beside words (÷, !!!) need not be in the name.
        public List<List<Term>> Lookup => Fields
            .Select(terms => Significant(Initial(terms) is null ? terms : terms[..^1]))
            .Where(terms => terms.Count > 0).ToList();

        public bool Admits(SearchCompletionDto item)
            => StartsAWord(Initial(Title), Artist is null ? $"{item.Artist} {item.Title}" : item.Title)
                && (Artist is null || StartsAWord(Initial(Artist), item.Artist));

        private string? Initial(List<Term> terms)
            => Several && terms is [.., { Words: [{ Length: 1 } letter], Spellings: [] }] ? letter : null;

        private static bool StartsAWord(string? initial, string text)
            => initial is null || Forms(text).Any(word => word.StartsWith(initial, StringComparison.Ordinal));
    }

    private static async Task ReadCandidatesAsync(string path, SearchCompletionKind kind, SearchText text, bool covers,
        List<(double Score, SearchCompletionDto Item, long? Reference)> candidates, CancellationToken cancellationToken)
    {
        (string table, string details, string joins) = kind switch
        {
            // A track's picture is its album's cover.
            SearchCompletionKind.Track => ("track", "t.title, c.name, t.date / 10000, t.length, t.shorter, t.longer, al.title, al.mbid, al.deezer, al.cover_release, al.cover_image, ac.name, al.min_tracks, al.max_tracks",
                "JOIN credit c ON c.id = t.credit LEFT JOIN album al ON al.rank = t.album LEFT JOIN credit ac ON ac.id = al.credit"),
            SearchCompletionKind.Artist => ("artist", "'', t.name, t.comment, t.mbid, t.deezer, t.rank", ""),
            _ => ("album", "t.title, c.name, t.date / 10000, t.min_tracks, t.max_tracks, y.name, t.secondary, t.bootleg, t.mbid, t.deezer, t.cover_release, t.cover_image",
                "JOIN credit c ON c.id = t.credit LEFT JOIN album_type y ON y.id = t.type"),
        };
        await using var connection = new SqliteConnection(ConnectionString(path));
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM sqlite_schema WHERE name = $table";
        command.Parameters.AddWithValue("$table", table);
        if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) == 0)
            return;
        command.CommandText = $"""
            SELECT t.listeners, {details}
            FROM {table}_fts f JOIN {table} t ON t.rank = f.rowid
            {joins}
            WHERE {table}_fts MATCH $match ORDER BY f.rowid LIMIT {Window}
            """;
        command.Parameters.AddWithValue("$match", MatchExpression(text.Lookup));
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string title = reader.GetString(1), artist = reader.GetString(2);
            int? Number(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);
            var item = kind switch
            {
                // The index keeps a track's usual length and how much shorter or longer its common recordings run.
                SearchCompletionKind.Track => new SearchCompletionDto(title, artist,
                    covers && !reader.IsDBNull(7) ? CoverUrl(reader, 8, reader.GetString(7), reader.IsDBNull(12) ? artist : reader.GetString(12)) : null,
                    Number(3), reader.IsDBNull(7) ? null : reader.GetString(7),
                    MinTrackCount: Number(13), MaxTrackCount: Number(14),
                    Length: Number(4), MinLength: Number(4) - Number(5), MaxLength: Number(4) + Number(6),
                    AlbumArtist: reader.IsDBNull(12) ? null : reader.GetString(12)),
                SearchCompletionKind.Artist => new SearchCompletionDto(title, artist, covers ? PictureUrl(reader, 4) : null,
                    Disambiguation: reader.IsDBNull(3) ? null : reader.GetString(3),
                    Id: reader.IsDBNull(4) ? null : new Guid(Convert.ToHexString((byte[])reader.GetValue(4)))),
                _ => new SearchCompletionDto(title, artist, covers ? CoverUrl(reader, 9, title, artist) : null, Number(3),
                    Type: reader.IsDBNull(6) ? null : reader.GetString(6),
                    SecondaryTypes: reader.IsDBNull(7) ? null : reader.GetString(7).Split('+'),
                    Bootleg: reader.GetBoolean(8), MinTrackCount: Number(4), MaxTrackCount: Number(5)),
            };
            // An artist's name is what the text should name, as a release's title is.
            double score = kind == SearchCompletionKind.Artist
                ? Score(text.TitleWords, null, text.Typed, artist, "", reader.GetInt64(0))
                : Score(text.TitleWords, text.ArtistWords, text.Typed, title, artist, reader.GetInt64(0));
            // An album search is after studio albums: live albums and compilations follow those as well
            // known, and a song's single comes after them as if a fifth as well known.
            candidates.Add((item.Type switch
            {
                "Single" => score - 1,
                "Album" when item.SecondaryTypes is null => score + 0.3,
                _ => score,
            }, item, kind == SearchCompletionKind.Artist ? ArtistIndex.Reference(path, reader.GetInt64(6)) : null));
        }
    }

    private static string ConnectionString(string path)
        => new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ToString();

    /// <summary>Closes the pooled connections to an index file, so it can be replaced or removed.</summary>
    internal static void Release(string path)
    {
        using var connection = new SqliteConnection(ConnectionString(path));
        SqliteConnection.ClearPool(connection);
    }

    // The address carries what the daemon needs to find the cover, so asking for it reads no index.
    // The album's MBID, Deezer link and Cover Art Archive release and image are four columns from first.
    private static string? CoverUrl(SqliteDataReader reader, int first, string title, string artist)
    {
        if (reader.IsDBNull(first))
            return null;
        static string Id(object bytes) => new Guid(Convert.ToHexString((byte[])bytes)).ToString();
        var hints = new List<string>();
        if (!reader.IsDBNull(first + 1))
            hints.Add($"deezer={reader.GetInt64(first + 1)}");
        if (!reader.IsDBNull(first + 2))
            hints.Add($"archive={Id(reader.GetValue(first + 2))}/{reader.GetInt64(first + 3)}");
        hints.Add($"artist={Uri.EscapeDataString(artist)}");
        hints.Add($"title={Uri.EscapeDataString(title)}");
        return $"/api/search-completions/covers/{Id(reader.GetValue(first))}?{string.Join('&', hints)}";
    }

    // An artist's picture, by its Deezer artist and MBID from first on, when the index has either.
    private static string? PictureUrl(SqliteDataReader reader, int first)
    {
        var hints = new List<string>();
        if (!reader.IsDBNull(first + 1))
            hints.Add($"deezer={reader.GetInt64(first + 1)}");
        if (!reader.IsDBNull(first))
            hints.Add($"artist={new Guid(Convert.ToHexString((byte[])reader.GetValue(first)))}");
        return hints.Count == 0 ? null : $"/api/search-completions/artist-pictures?{string.Join('&', hints)}";
    }

    // Exact title > title prefix > every word in the title > words spread over artist and title,
    // with a bonus for naming the artist, then log listeners. A leading "the" is optional.
    // With an artist field, the title's words rank the title and the artist's must name the artist.
    // The tokens are the words typed, canonical (SearchCompletionText.Words); a release's words match in any spelling.
    // A candidate found only through names it does not show (an artist's alias, an album's label, a track's writer)
    // follows those as well known whose shown names hold the words typed.
    // A name holding the text typed, unbroken (beatbox-002 in 03-BEATBOX-002), comes a little ahead.
    // Called for every candidate: each name is split once.
    internal static double Score(List<string> tokens, List<string>? artistTokens, string typed, string title, string artist, long listeners)
    {
        List<Term> titleTerms = Terms(title), artistTerms = Terms(artist);
        HashSet<string> artistWords = Forms(artistTerms), titleWords = Forms(titleTerms);
        // A typed symbol counts where the release has it and is stray where it does not.
        bool Kept(string token) => !IsSymbols(token) || artistWords.Contains(token) || titleWords.Contains(token);
        tokens = tokens.Where(Kept).ToList();
        artistTokens = artistTokens?.Where(Kept).ToList();
        List<string> rest = artistTokens is null ? tokens.Where(token => !artistWords.Contains(token)).ToList() : tokens;
        string restKey = WithoutThe(Key(rest)), titleKey = WithoutThe(Key(titleTerms));
        double tier = rest.Count == 0 ? 2.0 // Only the artist was typed: popularity orders the releases.
            : titleKey == restKey ? 4.5
            : titleKey.StartsWith(restKey, StringComparison.Ordinal) ? 3.5
            : Covers(rest, titleWords) ? 3.0
            : artistTokens is null ? 2.0
            : 0.5; // The title field's words are not in the title.
        if (artistTokens is not null)
            tier += artistTokens.Count > 0 && Covers(artistTokens, artistWords) ? 2.5 : 0;
        else if (rest.Count < tokens.Count)
            tier += WithoutThe(Key(artistTerms)) == WithoutThe(Key(tokens.Where(artistWords.Contains).ToList())) ? 1.5 : 1.0;
        // Words typed apart may be one word of the name (day dream, Daydream).
        bool Shown(string token) => artistWords.Contains(token) || titleWords.Contains(token)
            || artistWords.Concat(titleWords).Any(word => word.Contains(token, StringComparison.Ordinal));
        bool shown = tokens.Concat(artistTokens ?? []).Select((token, index) => index == 0 && token == "the" || Shown(token)).All(found => found);
        bool whole = Fold(title).Contains(typed, StringComparison.Ordinal) || artistTokens is null && Fold(artist).Contains(typed, StringComparison.Ordinal);
        return tier + 1.5 * Math.Log10(listeners + 1) - (shown ? 0 : 2) + (whole ? 0.5 : 0);
    }

    internal static string WithoutThe(string key) => key.Length > 3 && key.StartsWith("the", StringComparison.Ordinal) ? key[3..] : key;

    private static bool Covers(List<string> tokens, HashSet<string> words)
        => tokens.Select((token, index) => words.Contains(token)
            || index == tokens.Count - 1 && words.Any(word => word.StartsWith(token, StringComparison.Ordinal))).All(found => found);
}

/// <summary>A recoverable problem's warning, logged at most once every ten minutes.</summary>
internal sealed class SearchCompletionWarning(ILogger logger, string subject)
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);
    private long last = long.MinValue;

    public void Log(string reason, Exception? exception)
    {
        long now = Environment.TickCount64, previous = Interlocked.Read(ref last);
        if (previous != long.MinValue && now - previous < Interval.TotalMilliseconds)
            return;
        if (Interlocked.CompareExchange(ref last, now, previous) == previous)
            logger.LogWarning(exception, "{Subject} are unavailable: {Reason}", subject, reason);
    }

    /// <summary>Whether a web request failed because the service is unreachable, slow or answered nonsense, not because it was stopped.</summary>
    public static bool IsUnreachable(Exception exception, CancellationToken cancellationToken)
        => !cancellationToken.IsCancellationRequested
            && exception is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException;
}
