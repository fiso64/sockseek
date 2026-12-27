using Sockseek.Api;
using Sockseek.Core.Jobs;
using Sockseek.Core.Models;
using Sockseek.Core.Settings;

namespace Sockseek.Core.Services;

/// What is on disk of an earlier download: whether it passes skip-check, and which files are an album's.
internal static class DownloadedFiles
{
    /// Whether skip-check, where it is on, accepts the song's file.
    internal static bool SongPasses(SongQuery query, string path, DownloadSettings config)
    {
        var conditions = Conditions(config);
        if (conditions.Length == 0) return true;
        if (path.Length == 0) return false;
        try { return ConditionSatisfactionPolicy.LocalAudioFileSatisfies(conditions, path, query); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// Whether skip-check, where it is on, accepts the files in the album's folder.
    internal static bool AlbumPasses(AlbumQuery query, string path, DownloadSettings config, CancellationToken token)
    {
        var conditions = Conditions(config);
        if (conditions.Length == 0) return true;
        if (!Directory.Exists(path)) return false;
        var search = config.Search;
        var folderConditions = config.Skip.SkipCheck == SkipCheck.Preferred
            ? search.NecessaryFolderCond.With(search.PreferredFolderCond)
            : search.NecessaryFolderCond;
        var files = Directory.GetFiles(path, "*", SearchOption.AllDirectories);
        var audioPaths = files.Where(Utils.IsMusicFile).ToList();
        if (!ConditionSatisfactionPolicy.LocalAlbumFolderSatisfies(folderConditions, audioPaths.Count, files))
            return false;
        var audio = new List<ConditionFile>(audioPaths.Count);
        foreach (var audioPath in audioPaths)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var file = TagLib.File.Create(audioPath, Utils.AudioMetadataReadStyle);
                audio.Add(ConditionFile.From(file));
            }
            catch (Exception) { return false; }
        }
        return conditions.All(asked => ConditionSatisfactionPolicy.LocalAlbumSatisfies(audio, asked, search, query));
    }

    /// Whether a file already at a download's destination stays. One that cannot be read
    /// is an error, not a reason to replace it. The length limits don't apply to a folder's tracks.
    internal static bool KeepExistingOutput(SongJob? song, string path, bool inFolder)
        => song?.Config is not { } config || !Utils.IsMusicFile(path) || Conditions(config) is not { Length: > 0 } conditions
            || ConditionSatisfactionPolicy.LocalAudioFileSatisfies(
                inFolder ? [.. conditions.Select(asked => asked.WithoutLengthLimits())] : conditions, path, song.Query);

    /// What skip-check asks of a file, which has to meet each on its own; none where it is off.
    private static FileConditions[] Conditions(DownloadSettings config)
        => config.Skip.SkipCheck switch
        {
            SkipCheck.Preferred => [config.Search.NecessaryCond, config.Search.PreferredCond],
            SkipCheck.Required => [config.Search.NecessaryCond],
            _ => [],
        };

    private sealed record AlbumTrack(string Path, string Folder, string[] Artists, string Title, string Album, string[] AlbumArtists)
    {
        public bool IsOf(string? artist, string album) => Album == album && (artist == null
            || (AlbumArtists.Length > 0 ? AlbumArtists : Artists).Contains(artist));
    }

    // The recorded folder can hold other albums too, so the tags say which files belong to the
    // album. For a request without an album name, the song it names says which album that is.
    internal static List<string> AlbumTracks(string root, AlbumQuery query, CancellationToken token)
    {
        if (!Directory.Exists(root)) return [];
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string album = Normalize(query.Album.RemoveFt());
        string? artist = query.Artist.Length == 0 ? null : Normalize(query.Artist.RemoveFt());
        string title = query.Album.Length == 0 ? Normalize(query.SearchHint.RemoveFt()) : "";
        bool combineDiscs = SearchResultProjector.CanCombineDiscDirectories(query);

        var tracks = new List<AlbumTrack>();
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };
        foreach (string path in Directory.EnumerateFiles(root, "*", options))
        {
            token.ThrowIfCancellationRequested();
            // Only music is opened: TagLib is not thread-safe for images (mono/taglib-sharp, XmpTag.NameTable).
            if (Utils.IsMusicFile(path) && !IsUnfinished(path) && Read(path) is { } track) tracks.Add(track);
        }

        Func<AlbumTrack, bool> belongs = track => track.IsOf(artist, album);
        if (title.Length > 0)
        {
            if (tracks.Find(track => track.Title == title && (artist == null || track.Artists.Contains(artist))) is not { } named)
                return [];
            belongs = track => track.Folder == named.Folder && track.Album == named.Album;
        }
        // Different editions can have identical tags. Prefer the folder the user named.
        var folders = tracks.Where(belongs).GroupBy(track => track.Folder).ToList();
        var chosen = folders.Find(folder => Normalize(Path.GetFileName(folder.Key)) == album) ?? folders.FirstOrDefault();
        return chosen?.Select(track => track.Path).ToList() ?? [];

        AlbumTrack? Read(string path)
        {
            try
            {
                using var file = TagLib.File.Create(path, Utils.AudioMetadataReadStyle);
                var tag = file.Tag;
                string directory = Path.GetDirectoryName(path)!, albumDirectory = AlbumDirectory(directory);
                var track = new AlbumTrack(path, combineDiscs ? albumDirectory : directory,
                    tag.Performers.Select(Normalize).ToArray(), Normalize(tag.Title ?? ""), Normalize(tag.Album ?? ""),
                    tag.AlbumArtists.Select(Normalize).ToArray());
                // The recorded folder's own name can identify an untagged track, including one in a numbered disc.
                if (track.Album.Length > 0 || album.Length == 0 || albumDirectory != root || Normalize(Path.GetFileName(root)) != album)
                    return track;
                return track with
                {
                    Album = album,
                    AlbumArtists = artist != null && track.AlbumArtists.Length == 0 && track.Artists.Length == 0 ? [artist] : track.AlbumArtists,
                };
            }
            catch (Exception) { return null; }
        }

        // A disc folder's parent, but never one above the recorded folder.
        string AlbumDirectory(string directory) => directory == root ? directory : SearchResultProjector.AlbumFolder(directory);
    }

    private static string Normalize(string value) => value.Replace(" ", "").ToLowerInvariant();

    private static bool IsUnfinished(string path)
        => path.EndsWith(OutputStaging.IncompleteExtension, StringComparison.OrdinalIgnoreCase)
            || Utils.NormalizedPath(path).Split('/').Contains(OutputStaging.DirectoryName, StringComparer.OrdinalIgnoreCase);
}
