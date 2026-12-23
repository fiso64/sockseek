using Sockseek.Core.Models;
using Soulseek;

namespace Sockseek.Core.Services;

/// <summary>
/// Finds a peer's whole folder by searching. Peers return the files whose full path has
/// every word of the search, so words from a folder's own path return everything below
/// it, subfolders included, unless the peer cut its answer short.
/// </summary>
internal static class FolderSearch
{
    /// <summary>
    /// Peers cut an answer at a number of files they choose, by default 300 in Nicotine+
    /// and 500 in slskd. An answer with fewer files than this is taken to be whole.
    /// </summary>
    public const int WholeAnswerLimit = 100;

    /// <summary>For a search sent to one peer, which is over once that peer answers.</summary>
    public static readonly SearchOptions Options = new(searchTimeout: 5_000, responseLimit: 1, filterResponses: false);

    private static readonly char[] Separators =
        [.. Enumerable.Range(0, 128).Select(value => (char)value).Where(value => !char.IsLetterOrDigit(value))];

    /// <summary>The search that finds a folder, or none if its path has no plain word longer than one letter.</summary>
    public static SearchQuery? QueryFor(PeerDirectoryIdentity directory)
    {
        string[] words = [.. Words(directory).Distinct()];
        return words.Any(word => word.Length > 1)
            ? SearchQuery.FromText(Searcher.CleanSearchString(string.Join(' ', words), removeSpecialChars: false))
            : null;
    }

    /// <summary>Whether every file in the folder matches one of the searches.</summary>
    public static bool AnyFindsWhole(PeerDirectoryIdentity directory, IEnumerable<SearchQuery> queries)
    {
        var words = Words(directory).ToHashSet(StringComparer.Ordinal);
        return queries.Any(query => query.Exclusions.Count == 0 && query.Terms.All(term => term.StartsWith('*')
            ? words.Any(word => word.EndsWith(term[1..].ToLowerInvariant(), StringComparison.Ordinal))
            : term.ToLowerInvariant().Split(Separators, StringSplitOptions.RemoveEmptyEntries).All(words.Contains)));
    }

    // Words with symbols or combining accents are left out: clients split them differently.
    private static IEnumerable<string> Words(PeerDirectoryIdentity directory)
    {
        string path = directory.FolderPath.Replace('/', '\\');
        // Some clients put a random share name such as "@@abcde" first, which searches do not match.
        if (path.StartsWith("@@", StringComparison.Ordinal))
            path = path.Split('\\', 2).ElementAtOrDefault(1) ?? "";
        return path.ToLowerInvariant().Split(Separators, StringSplitOptions.RemoveEmptyEntries)
            .Where(word => word.All(char.IsLetterOrDigit));
    }
}
