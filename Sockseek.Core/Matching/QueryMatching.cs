using Sockseek.Core.Models;

namespace Sockseek.Core.Services;

// Derived matching/search terms only; source metadata remains unchanged.
internal static class QueryMatching
{
    // Sources join several artists with ';' or ','. A name that itself has a comma
    // is rare enough that splitting it costs less than never finding joined artists.
    public static readonly char[] ArtistSeparators = [';', ','];

    public static string[] ArtistNames(string artist)
        => artist.Split(ArtistSeparators, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    public static string[] Artists(string artist)
        => ArtistNames(artist)
            .SelectMany(Titles)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public static string[] Titles(string title)
    {
        if (title.Length == 0)
            return [];
        string withoutCredits = title.RemoveFt();
        return withoutCredits.Length > 0 && withoutCredits != title
            ? [title, withoutCredits]
            : [title];
    }

    // A title or album that is (part of) the artist's name appears in every path
    // that names the artist, so finding it there says nothing about the file.
    public static bool NamesArtist(string value, string artist)
        => value.Length > 0 && artist.ContainsWithBoundary(value, ignoreCase: true);

    public static bool GroupIdentityMatches(SongQuery candidate, SongQuery query)
    {
        if (query.Title.Length > 0 && !FileConditions.StrictStringAny(candidate.Title, Titles(query.Title)))
            return false;

        if (query.Artist.Length == 0)
            return true;
        var artists = Artists(query.Artist);
        if (FileConditions.StrictStringAny(candidate.Artist, artists, boundarySkipWs: false))
            return true;

        string preparedTitle = FileConditions.StrictStringPreprocess(candidate.Title);
        foreach (string artist in artists)
        {
            if (candidate.Title.ContainsInBrackets(artist, ignoreCase: true)
                && FileConditions.StrictStringPrepared(preparedTitle,
                    FileConditions.StrictStringPreprocess(artist, removeSlash: true), boundarySkipWs: false))
                return true;
        }

        return false;
    }
}
