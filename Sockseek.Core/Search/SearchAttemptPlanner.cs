using Sockseek.Core.Models;
using Sockseek.Core.Settings;
using Soulseek;

namespace Sockseek.Core.Services;

/// <param name="WildcardMatch">Set on a wildcard search: what its results must match even where
/// <paramref name="Conditions"/> are not enforced, as peers match wildcards loosely.</param>
internal sealed record SearchAttempt(SearchQuery Query, FileConditions Conditions, int Timeout, FileConditions? WildcardMatch = null)
{
    /// <summary>Run only if no peer has answered an earlier attempt.</summary>
    public bool OnlyWhenUnanswered => WildcardMatch != null;
}

// Each batch completes before the executor decides whether to try the next one.
internal static class SearchAttemptPlanner
{
    // Fallbacks follow a search that already waited the full time for nothing.
    private const int MaxFallbackTimeout = 5_000;

    private sealed record Variant(string Text, FileConditions Conditions, FileConditions? WildcardMatch = null);

    public static IReadOnlyList<SearchAttempt[]> Create(SongQuery query, SearchSettings search)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(search.FallbackLevel);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(search.FallbackLevel, 4);
        ArgumentOutOfRangeException.ThrowIfNegative(search.MaxFallbackAttempts);

        int level = search.FallbackLevel;
        int remaining = search.MaxFallbackAttempts;
        var batches = new List<SearchAttempt[]>();
        var seen = new List<(string Key, FileConditions Conditions)>();
        bool normalSearch = true;

        foreach (var variants in GenerateBatches(query, search, level))
        {
            if (!normalSearch && remaining == 0)
                break;

            var attempts = new List<SearchAttempt>();
            foreach (var variant in variants)
            {
                if (!normalSearch && remaining == 0)
                    break;

                // TODO: Decide how Song and Album Search treat Soulseek's -term exclusion.
                // Cleaning strips '-' by default, so a user cannot use it. With
                // --no-remove-special-chars it reaches SearchQuery.FromText unescaped, so an
                // imported artist or title such as "Song -Live" silently excludes "live".
                // Syntax the user typed and punctuation in imported text need to be told
                // apart before this point. A word-leading '*' is kept as a wildcard for both.
                string text = Searcher.CleanSearchString(variant.Text, !search.NoRemoveSpecialChars);
                if (string.IsNullOrWhiteSpace(text))
                    continue;

                var networkQuery = SearchQuery.FromText(text);
                string key = QueryKey(networkQuery, search.RemoveSingleCharSearchTerms);
                if (seen.Any(previous => previous.Key == key && previous.Conditions.Equals(variant.Conditions)))
                    continue;

                seen.Add((key, variant.Conditions));
                attempts.Add(new SearchAttempt(networkQuery, variant.Conditions,
                    normalSearch ? search.SearchTimeout : Math.Min(search.SearchTimeout, MaxFallbackTimeout), variant.WildcardMatch));
                if (!normalSearch)
                    remaining--;
            }

            if (attempts.Count > 0)
                batches.Add(attempts.ToArray());
            normalSearch = false;
        }

        return batches;
    }

    private static IEnumerable<IEnumerable<Variant>> GenerateBatches(SongQuery query, SearchSettings search, int level)
    {
        string title = query.Title.Length > 0 ? query.Title : query.Album;
        yield return WithDiacritics($"{query.Artist} {title}".Trim(), search.NecessaryCond,
            includeAlternative: !query.ArtistMaybeWrong);

        // Existing recovery for uncertain artist metadata is available even at level 0.
        if (query.ArtistMaybeWrong && query.Title.Length > 0)
            yield return UncertainArtistSearch(query, search);

        if (level >= 1)
            foreach (var batch in ArtistFallbacks(query, title, search, level))
                yield return batch;

        if (level >= 3)
            yield return BlockedPhraseFallbacks(query, title, search);
        
        // TODO: Level 4 isn't very useful in its current form, but could be.
        if (level >= 4)
        {
            yield return AlbumAndLengthFallbacks(query, search);
            yield return BroadFallbacks(query, search);
        }
    }

    private static Variant[] WithDiacritics(string text, FileConditions conditions, bool includeAlternative = true)
    {
        var original = new Variant(text, conditions);
        if (includeAlternative && text.RemoveDiacriticsIfExist(out string plain))
            return [original, new Variant(plain, conditions)];
        return [original];
    }

    private static Variant[] UncertainArtistSearch(SongQuery query, SearchSettings search)
    {
        var inferred = Searcher.InferSongQuery(query.Title, new SongQuery());
        var conditions = new FileConditions(search.NecessaryCond)
        {
            StrictTitle = inferred.Title == query.Title,
            StrictArtist = false,
        };
        return [new Variant($"{inferred.Artist} {inferred.Title}", conditions)];
    }

    private static IEnumerable<Variant[]> ArtistFallbacks(SongQuery query, string title, SearchSettings search, int level)
    {
        if (query.ArtistMaybeWrong || query.Artist.Length == 0)
            yield break;

        string cleanTitle = title.RemoveFt();
        if (cleanTitle.Length == 0)
            yield break;

        IEnumerable<string> artists = QueryMatching.ArtistNames(query.Artist);
        if (level == 1)
            artists = artists.Take(1);

        foreach (string artist in artists)
        {
            string cleanArtist = artist.RemoveFt();
            if (cleanArtist.Length > 0)
                yield return WithDiacritics($"{cleanArtist} {cleanTitle}", search.NecessaryCond);
        }
    }

    // The server drops a search that contains every word of a phrase it blocks, and
    // answers a word written as "*ord". Which phrases it blocks is not published, and
    // each has a word in the artist or in the title, so wildcarding one field at a
    // time gets past any of them. A blocked search is answered by nobody, so these
    // run only then, and together, as a block does not show which field it is on.
    // Peers match a wildcard loosely; the wildcarded field is therefore required to
    // match the result exactly.
    private static IEnumerable<Variant> BlockedPhraseFallbacks(SongQuery query, string title, SearchSettings search)
    {
        string artist = QueryMatching.ArtistNames(query.Artist).FirstOrDefault()?.RemoveFt() ?? "";
        title = title.RemoveFt();
        if (artist.Length == 0 || title.Length == 0)
            yield break;

        bool clean = !search.NoRemoveSpecialChars;
        if (Wildcarded(artist, clean) is { } wildArtist)
            yield return new Variant($"{wildArtist} {title}",
                new FileConditions(search.NecessaryCond) { StrictArtist = !query.ArtistMaybeWrong },
                WildcardMatch: new FileConditions { StrictArtist = !query.ArtistMaybeWrong });
        if (Wildcarded(title, clean) is { } wildTitle)
            yield return new Variant($"{artist} {wildTitle}",
                query.Title.Length > 0
                    ? new FileConditions(search.NecessaryCond) { StrictTitle = true }
                    : new FileConditions(search.NecessaryCond) { StrictAlbum = true },
                WildcardMatch: new FileConditions { StrictTitle = query.Title.Length > 0, StrictAlbum = query.Title.Length == 0 });
    }

    // Words of one or two letters are left alone: a wildcard on them matches nearly anything.
    private static string? Wildcarded(string text, bool removeSpecialChars)
    {
        string[] words = Searcher.CleanSearchString(text, removeSpecialChars)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool any = false;
        for (int i = 0; i < words.Length; i++)
        {
            if (words[i].Length < 3 || words[i][0] == '*')
                continue;
            words[i] = "*" + words[i][1..];
            any = true;
        }
        return any ? string.Join(' ', words) : null;
    }

    private static IEnumerable<Variant> AlbumAndLengthFallbacks(SongQuery query, SearchSettings search)
    {
        if (query.ArtistMaybeWrong || query.Artist.Length == 0 || query.Title.Length == 0)
            yield break;

        if (query.Album.Length > 0)
        {
            var conditions = new FileConditions(search.NecessaryCond) { StrictTitle = true, StrictAlbum = true };
            yield return new Variant($"{query.Artist} {query.Album}", conditions);
        }

        if (query.Length != -1 && search.NecessaryCond.ChecksSongLength)
        {
            var conditions = new FileConditions(search.NecessaryCond)
            {
                LengthTolerance = -1,
                StrictTitle = true,
                StrictArtist = true,
            };
            yield return new Variant($"{query.Artist} {query.Title}", conditions);
        }
    }

    private static IEnumerable<Variant> BroadFallbacks(SongQuery query, SearchSettings search)
    {
        var effectiveQuery = query.ArtistMaybeWrong ? Searcher.InferSongQuery(query.Title, new SongQuery()) : query;
        var conditions = new FileConditions(search.NecessaryCond)
        {
            LengthTolerance = search.NecessaryCond.ChecksSongLength ? -1 : search.NecessaryCond.LengthTolerance,
            StrictTitle = !query.ArtistMaybeWrong,
            StrictArtist = !query.ArtistMaybeWrong,
        };

        if (query.Album.Length > 3)
            yield return new Variant(query.Album, new FileConditions(conditions) { StrictAlbum = true });

        string title = effectiveQuery.Title.RemoveFt();
        if (title.Length > 3 && query.Artist.Length > 0)
            yield return new Variant(title, new FileConditions(conditions));

        if (effectiveQuery.Artist.Length > 3 && query.Title.Length > 0)
            yield return new Variant(effectiveQuery.Artist, new FileConditions(conditions));
    }

    private static string QueryKey(SearchQuery query, bool removeSingleCharTerms)
    {
        // Term order and repeated terms do not change network matching.
        var terms = query.Terms.Where(term => !removeSingleCharTerms || term.Length > 1);
        return string.Join('\0', terms.Distinct().Order(StringComparer.Ordinal)) + '\u0001'
            + string.Join('\0', query.Exclusions.Distinct().Order(StringComparer.Ordinal));
    }
}
