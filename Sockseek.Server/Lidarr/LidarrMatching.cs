using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Sockseek.Api;

namespace Sockseek.Server.Lidarr;

/// <summary>A quality by the name Lidarr reads from a release title, best first in <see cref="All"/>.</summary>
/// <param name="FileFloor">The lowest bitrate a file of such an album has: the tracks of a VBR album differ.</param>
internal sealed record LidarrQuality(string Name, string Format, int MinBitrate = 0, int MaxBitrate = int.MaxValue,
    int? MinBitDepth = null, int? MaxBitDepth = null, int? FileFloor = null)
{
    public static readonly LidarrQuality[] All =
    [
        new("FLAC 24bit", "flac", MinBitDepth: 17),
        new("FLAC", "flac", MaxBitDepth: 16),
        new("MP3 320", "mp3", 315, FileFloor: 315),
        new("MP3 256", "mp3", 256, 256, FileFloor: 250),
        new("MP3 192", "mp3", 192, 192, FileFloor: 190),
        new("MP3 VBR V0", "mp3", 220, FileFloor: 170),
        new("MP3 VBR V2", "mp3", 170, FileFloor: 130),
        new("AAC 256", "m4a", 250, 400, FileFloor: 200),
    ];

    /// <summary>The quality of an album by its tracks: that of a typical one, or the next lower one that all of them reach.</summary>
    public static LidarrQuality? Of(IReadOnlyList<FileMetadataDto> tracks)
    {
        if (tracks.Count == 0 || Of(tracks.OrderBy(track => track.Bitrate).ElementAt(tracks.Count / 2)) is not { } typical) return null;
        return All.SkipWhile(quality => quality != typical).FirstOrDefault(quality => tracks.All(quality.Accepts));
    }

    private static LidarrQuality? Of(FileMetadataDto file)
    {
        string format = FormatOf(file);
        return All.FirstOrDefault(quality => quality.Format == format
            && (quality.MinBitrate == 0 || file.Bitrate >= quality.MinBitrate && file.Bitrate <= quality.MaxBitrate)
            && (quality.MinBitDepth is not int min || file.BitDepth >= min)
            && (quality.MaxBitDepth is not int max || (file.BitDepth ?? max) <= max));
    }

    /// <summary>Whether a track may be in an album of this quality, as <see cref="Conditions"/> has it.</summary>
    private bool Accepts(FileMetadataDto file) => FormatOf(file) == Format
        && !(file.Bitrate < FileFloor) && !(file.BitDepth < MinBitDepth) && !(file.BitDepth > MaxBitDepth);

    private static string FormatOf(FileMetadataDto file)
        => (string.IsNullOrEmpty(file.Extension) ? Path.GetExtension(file.Name) : file.Extension).TrimStart('.').ToLowerInvariant();

    /// <summary>Takes the daemon's own conditions on quality away: Lidarr decides about it.</summary>
    public static readonly FileConditionsPatchDto AnyQuality = new(Formats: new(Replace: []), ClearMinBitrate: true, ClearMaxBitrate: true,
        ClearMinSampleRate: true, ClearMaxSampleRate: true, ClearMinBitDepth: true, ClearMaxBitDepth: true);

    public FileConditionsPatchDto Conditions => AnyQuality with
    {
        Formats = new(Replace: [Format]),
        MinBitrate = FileFloor, ClearMinBitrate = FileFloor == null ? true : null,
        MinBitDepth = MinBitDepth, ClearMinBitDepth = MinBitDepth == null ? true : null,
        MaxBitDepth = MaxBitDepth, ClearMaxBitDepth = MaxBitDepth == null ? true : null,
    };
}

/// <summary>Whether names and files are what Lidarr means by its own.</summary>
internal static partial class LidarrMatching
{
    /// <summary>
    /// A name as compared: without case, accents, punctuation and a leading "The", which Lidarr takes out
    /// of what it searches for. A name of punctuation alone is compared as it is.
    /// </summary>
    public static string Clean(string name)
    {
        var letters = new StringBuilder(name.Length);
        foreach (char c in LeadingThe().Replace(name.Trim(), "").Normalize(NormalizationForm.FormD))
            if (char.IsLetterOrDigit(c)) letters.Append(char.ToLowerInvariant(c));
        return letters.Length > 0 ? letters.ToString() : name.Trim();
    }

    /// <summary>An album of Lidarr's as Soulseek is searched for it.</summary>
    public static AlbumQueryDto Query(string artist, string album) => new(artist == "Various Artists" ? null : artist, album);

    /// <summary>Lidarr calls the artist of compilations VA when it searches.</summary>
    public static bool SameArtist(string searched, string artist)
        => Clean(searched) == Clean(artist == "Various Artists" ? "VA" : artist);

    /// <summary>An album is searched for by its title and what tells it apart from others of that title.</summary>
    public static bool SameAlbum(string searched, LidarrAlbum album)
        => Clean(searched) is var name && (name == Clean(album.Title) || name == Clean($"{album.Title} {album.Disambiguation}"));

    /// <summary>
    /// Whether Lidarr takes a title it read for the album it searches for. Its own comparison, to the letter: it
    /// drops small words inside a title but not at its ends, so "F♯ A", as it reads "F♯ A♯ ∞", is another album.
    /// </summary>
    public static bool IsAnswer(string read, string title)
    {
        return AsLidarr(read) == AsLidarr(title);

        static string AsLidarr(string name) => long.TryParse(name, out _) ? name
            : string.Concat(DroppedByLidarr().Replace(Percent().Replace(name, "percent"), "").ToLowerInvariant()
                .Normalize(NormalizationForm.FormD).Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark));
    }

    /// <summary>Release names for an album, the plainest first. Which of them Lidarr reads correctly depends on the names.</summary>
    public static IEnumerable<string> Titles(string artist, LidarrAlbum album, string quality)
    {
        string year = album.ReleaseDate is { Year: > 1 } date ? date.Year.ToString(CultureInfo.InvariantCulture) : "";
        string end = year.Length == 0 ? $"[{quality}]" : $"({year}) [{quality}]";
        yield return $"{artist} - {album.Title} {end}";
        string plain = string.Join(' ', album.Title.Split([' ', '(', ')', '[', ']'], StringSplitOptions.RemoveEmptyEntries));
        if (plain.Length > 0 && plain != album.Title) yield return $"{artist} - {plain} {end}";
        if (!string.IsNullOrWhiteSpace(album.Disambiguation))
        {
            yield return $"{artist} - {album.Title} {album.Disambiguation} {end}";
            yield return $"{artist} - {album.Disambiguation} {end}";
        }
        yield return $"{artist}-{album.Title}-WEB-{quality}{(year.Length == 0 ? "" : $"-{year}")}";
    }

    /// <summary>Each file's track, when every file is one and every track has one. Null otherwise.</summary>
    public static List<(LidarrFile File, LidarrTrack Track)>? MatchAll(IReadOnlyList<LidarrFile> files, IReadOnlyList<LidarrTrack> tracks)
    {
        if (files.Count == 0 || files.Count != tracks.Count) return null;
        // Sides of a record are numbered A1, B1: a track's place on its medium counts, not its number.
        var numbers = tracks.GroupBy(track => track.MediumNumber)
            .SelectMany(medium => medium.OrderBy(track => track.AbsoluteTrackNumber).Select((track, index) => (track.Id, Number: index + 1)))
            .ToDictionary(track => track.Id, track => track.Number);
        var fits = (from file in files from track in tracks
                    let fit = Fit(file, track, numbers[track.Id])
                    where fit != null
                    orderby fit descending
                    select (File: file, Track: track)).ToList();
        var matched = new List<(LidarrFile File, LidarrTrack Track)>();
        foreach (var (file, track) in fits)
            if (!matched.Any(match => match.File == file || match.Track == track)) matched.Add((file, track));
        return matched.Count == files.Count ? matched : null;
    }

    // How well a file fits a track, or null when it is not that track. A name needs roughly the right
    // length, a number alone needs nearly the exact one, and without a length only a name counts.
    private static double? Fit(LidarrFile file, LidarrTrack track, int number)
    {
        string name = Path.GetFileNameWithoutExtension(file.Path.Replace('\\', '/'));
        string title = Clean(track.Title);
        bool named = Clean(name).Contains(title, StringComparison.Ordinal) || Clean(file.AudioTags?.Title ?? "") == title;
        int? tagged = file.AudioTags?.TrackNumbers?.FirstOrDefault();
        // 101 is the first track of the first disc.
        int? written = LeadingNumber().Match(name) is { Success: true } match
            ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) % 100 : null;
        bool numbered = (tagged > 0 ? tagged : written) == number;
        double seconds = file.AudioTags?.Duration.TotalSeconds ?? 0;
        bool timed = seconds > 0 && track.Duration > 0;
        double apart = Math.Abs(seconds - track.Duration / 1000.0);
        if (!(named && (!timed || apart <= 10) || numbered && timed && apart <= 3)) return null;
        return (named ? 100 : 0) + (numbered ? 50 : 0) - (timed ? apart : 0);
    }

    [GeneratedRegex(@"^the\s+", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingThe();

    [GeneratedRegex(@"((?:\b|_)(?<!^)([aà](?!$)|an|the|and|or|of)(?!$)(?:\b|_))|\W|_", RegexOptions.IgnoreCase)]
    private static partial Regex DroppedByLidarr();

    [GeneratedRegex(@"(?<=\b\d+)%")]
    private static partial Regex Percent();

    // 01, 1-01 (disc and track) and 101.
    [GeneratedRegex(@"^(?:\d{1,2}[-._])?(\d{1,3})(?=\D)")]
    private static partial Regex LeadingNumber();
}
