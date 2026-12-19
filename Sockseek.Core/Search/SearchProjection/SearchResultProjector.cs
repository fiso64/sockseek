using Sockseek.Api;
using System.Buffers;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Soulseek;
using Sockseek.Core.Jobs;
using Sockseek.Core.Models;
using Sockseek.Core.Settings;

namespace Sockseek.Core.Services;

public static partial class SearchResultProjector
{
    public static List<FileCandidate> SortedTrackCandidates(
        IEnumerable<(SearchResponse Response, Soulseek.File File)> rawResults,
        SongQuery query,
        SearchSettings search,
        ConcurrentDictionary<string, int> peerFailureCounts)
        => SortedTrackCandidates(
            rawResults.Select((result, index) => SearchProjectionInput.FromLive(
                index + 1L, index + 1, result.Response, result.File, DateTimeOffset.UnixEpoch)),
            query,
            search,
            peerFailureCounts);

    public static List<FileCandidate> SortedTrackCandidates(
        IEnumerable<SearchProjectionInput> rawResults,
        SongQuery query,
        SearchSettings search,
        ConcurrentDictionary<string, int> peerFailureCounts,
        bool includeFullResults = true)
    {
        var sorter = new IncrementalResultSorter(
            query,
            search,
            peerFailureCounts,
            requireFileSatisfies: !includeFullResults);
        sorter.AddRange(rawResults);
        return sorter.SnapshotProjectedFiles()
            .Select(file => file.Input.ToFileCandidate(file.ConditionFacts))
            .ToList();
    }

    public static List<SongJob> GroupTracks(
        IEnumerable<(SearchResponse Response, Soulseek.File File)> rawResults,
        SongQuery query,
        SearchSettings search,
        ConcurrentDictionary<string, int> peerFailureCounts)
        => GroupTracks(rawResults.Select((result, index) => SearchProjectionInput.FromLive(
            index + 1L, index + 1, result.Response, result.File, DateTimeOffset.UnixEpoch)),
            query, search, peerFailureCounts);

    public static List<SongJob> GroupTracks(
        IEnumerable<SearchProjectionInput> rawResults,
        SongQuery query,
        SearchSettings search,
        ConcurrentDictionary<string, int> peerFailureCounts)
        => GroupTracks(rawResults, query, search, peerFailureCounts, requiredConditionsAlreadyApplied: false);

    internal static List<SongJob> GroupTracks(
        IEnumerable<SearchProjectionInput> rawResults,
        SongQuery query,
        SearchSettings search,
        ConcurrentDictionary<string, int> peerFailureCounts,
        bool requiredConditionsAlreadyApplied)
    {
        var projector = new IncrementalTrackGroupProjector(query, search, peerFailureCounts);
        if (requiredConditionsAlreadyApplied) projector.AddAdmittedRange(rawResults);
        else projector.AddRange(rawResults);
        return projector.Snapshot();
    }

    internal static bool TrackGroupProjectionIncludes(
        SearchProjectionInput input,
        SongQuery query,
        SearchSettings search)
        => ConditionSatisfactionPolicy.SearchFileSatisfies(search.NecessaryCond, input, query);

    public static List<AlbumFolder> AlbumFolders(
        IEnumerable<(SearchResponse Response, Soulseek.File File)> rawResults,
        AlbumQuery query,
        SearchSettings search,
        ConcurrentDictionary<string, int>? peerFailureCounts = null,
        bool ignoreStringSortConditions = false,
        FolderSortMode sortMode = FolderSortMode.AlbumRanked,
        bool enforceMinimumTrackCount = true)
        => AlbumFolders(
            rawResults.Select((result, index) => SearchProjectionInput.FromLive(
                index + 1L,
                index + 1,
                result.Response,
                result.File,
                DateTimeOffset.UnixEpoch)),
            query, search, peerFailureCounts, ignoreStringSortConditions, sortMode, enforceMinimumTrackCount);

    public static List<AlbumFolder> AlbumFolders(
        IEnumerable<SearchProjectionInput> rawResults,
        AlbumQuery query,
        SearchSettings search,
        ConcurrentDictionary<string, int>? peerFailureCounts = null,
        bool ignoreStringSortConditions = false,
        FolderSortMode sortMode = FolderSortMode.AlbumRanked,
        bool enforceMinimumTrackCount = true,
        RejectionTally? rejections = null)
    {
        var plan = new AlbumFolderProjectionPlan(
            query,
            search,
            peerFailureCounts,
            ignoreStringSortConditions,
            sortMode,
            enforceMinimumTrackCount);
        List<EvaluatedAlbumProjectionInput> evaluated = plan.EvaluateToList(rawResults, rejections);
        List<AlbumFolder> folders = plan.ProjectEvaluatedResults(evaluated, rejections);
        return sortMode == FolderSortMode.AlbumRanked ? AlbumTrackCountConsensus.Rank(folders, query, search) : folders;
    }

    // All callers supply admitted rows with their original condition/ranking
    // evidence. Grouping cannot silently evaluate those conditions again.
    internal static List<AlbumFolder> AlbumFoldersFromResults(
        IEnumerable<EvaluatedAlbumProjectionInput> results,
        AlbumQuery query,
        SearchSettings search,
        bool useAlbumFolderQualityRanking,
        bool enforceMinimumTrackCount,
        RejectionTally? rejections = null)
    {
        var dirStructure = new Dictionary<PeerPathKey, AlbumFolderBuilder>();
        foreach (var evaluated in results)
        {
            SearchProjectionInput input = evaluated.Input;
            if (evaluated.DirectoryPath is not { } path) continue;
            var key = new PeerPathKey(input.Username, path);
            if (!dirStructure.TryGetValue(key, out var value))
                dirStructure[key] = new AlbumFolderBuilder(key.Username, key.RemotePath, evaluated);
            else
                value.Add(evaluated);
        }

        MergeChildDirectories(dirStructure);
        var activeQuality = AlbumQualityPolicy.ActiveConditions(search.NecessaryCond);
        foreach (var folder in dirStructure.Values)
        {
            if (activeQuality.IsActive)
                folder.RefreshQualityCoverage(search.NecessaryCond, activeQuality);
            else
                folder.RefreshInactiveQualityCoverage();
        }

        var folders = new List<AlbumFolder>();
        var inferDefault = new SongQuery { Artist = query.Artist, Album = query.Album };

        IEnumerable<AlbumFolderBuilder> orderedFolders;
        IEnumerable<AlbumFolderBuilder> candidateFolders = dirStructure.Values;
        if (activeQuality.IsActive)
            candidateFolders = candidateFolders.Where(folder =>
                ConditionSatisfactionPolicy.AlbumQualityIsAcceptable(folder.QualityCoverage, search)
                || rejections?.Admit(ResultRejection.FolderQuality) == true);

        if (useAlbumFolderQualityRanking)
        {
            orderedFolders = candidateFolders.Order(AlbumFolderBuilderComparer.Instance);
        }
        else
        {
            orderedFolders = candidateFolders
                .OrderBy(x => x.Username, StringComparer.Ordinal)
                .ThenBy(x => x.FolderPath, StringComparer.Ordinal);
        }

        foreach (var folder in orderedFolders)
        {
            if (folder.MusicCount == 0) continue;
            ResultRejection folderRejection = ConditionSatisfactionPolicy.SearchAlbumFolderRejection(
                search.NecessaryFolderCond,
                folder.MusicCount,
                folder.Files.Select(file => file.Input.Filename),
                query,
                search,
                enforceMinimumTrackCount);
            if (folderRejection != ResultRejection.None)
            {
                rejections?.Add(folderRejection);
                continue;
            }

            if (folder.Files.Count > 1)
                folder.Files.Sort(AlbumFolderFileComparer.Instance);

            var qualityCoverage = folder.QualityCoverage;
            if (!ConditionSatisfactionPolicy.AlbumQualityIsAcceptable(qualityCoverage, search))
                continue;

            folders.Add(new AlbumFolder(
                folder.Username,
                folder.FolderPath,
                folder.Files.Select(file => file.File).ToArray(),
                inferDefault,
                folder.MusicCount,
                SortedAudioLengths(folder.Files),
                RepresentativeAudioFilename(folder.Files),
                qualityCoverage,
                folder.FolderBest));
        }

        return folders;
    }

    private static int[] SortedAudioLengths(List<AlbumFolderFile> folderFiles)
        => folderFiles
            .Where(f => f.IsMusic)
            .Select(f => f.Input.Length ?? -1)
            .OrderBy(x => x)
            .ToArray();

    private static string? RepresentativeAudioFilename(List<AlbumFolderFile> folderFiles)
        => folderFiles.FirstOrDefault(f => f.IsMusic).Input?.Filename;

    public static List<AlbumJob> GroupAlbums(
        IEnumerable<AlbumFolder> albums,
        AlbumQuery query,
        SearchSettings search)
    {
        var projector = new IncrementalAlbumGroupProjector(query, search);
        projector.ResetBatch(albums);
        return projector.Snapshot();
    }

    internal static AlbumJob CreateAlbumGroupJob(AlbumQuery query, List<AlbumFolder> versions)
    {
        var repFolder = versions.FirstOrDefault()?.FolderPath;
        var itemName = !string.IsNullOrWhiteSpace(repFolder)
            ? Utils.GetBaseNameSlsk(repFolder)
            : null;
        // Populate Album so each job gets a unique index key. Without this, all
        // group album jobs share the same key (artist + empty album), causing
        // index collisions: the last write wins and all albums on rerun match the
        // same path.
        var jobQuery = !string.IsNullOrWhiteSpace(itemName)
            ? new AlbumQuery(query) { Album = itemName }
            : query;
        var newJob = new AlbumJob(jobQuery);
        newJob.Results = versions;
        if (itemName != null)
            newJob.ItemName = itemName;
        return newJob;
    }

    // Album search is still file-based under the hood, so we project the album query into:
    // 1. a network search query (Artist + Album, or SearchHint when Album is empty)
    // 2. a file-match/sort query used by StrictTitle and album-mode sorting
    public static SongQuery AlbumNetworkQuery(AlbumQuery query)
        => new()
        {
            Artist = query.Artist,
            Title = query.Album.Length > 0 ? query.Album : query.SearchHint,
            Album = query.Album,
            ArtistMaybeWrong = query.ArtistMaybeWrong,
        };

    // Album search still uses Artist + Album (or SearchHint when Album is empty) for
    // the network query, but filename-level StrictTitle logic should only ever apply to
    // the optional song-title hint, never to the album name itself.
    public static SongQuery AlbumFileMatchQuery(AlbumQuery query)
        => new()
        {
            Artist = query.Artist,
            Title = query.SearchHint,
            Album = query.Album,
            ArtistMaybeWrong = query.ArtistMaybeWrong,
        };

    internal static bool CanCombineDiscDirectories(AlbumQuery query)
        => !IsDiscOf(query.Album, "") && !IsDiscOf(query.Artist, "");

    /// <summary>Album folders of search results, worked out once for each run of files from one folder.</summary>
    internal sealed class AlbumDirectoryPaths(bool combineDiscs)
    {
        private string lastFile = "";
        private int lastSeparator = -1;
        private string? lastPath;

        public string? For(string filename)
        {
            int separator = LastDirectorySeparator(filename);
            if (separator != lastSeparator || !filename.AsSpan(0, Math.Max(0, separator)).SequenceEqual(lastFile.AsSpan(0, Math.Max(0, separator))))
            {
                ReadOnlySpan<char> folder = AlbumDirectoryPath(filename.AsSpan(), combineDiscs);
                lastPath = folder.IsEmpty ? null : folder.ToString();
                (lastFile, lastSeparator) = (filename, separator);
            }
            return lastPath;
        }
    }

    internal static ReadOnlySpan<char> AlbumDirectoryPath(ReadOnlySpan<char> filename, bool combineDiscs)
    {
        int separator = LastDirectorySeparator(filename);
        // Bare files have no advertised album folder. They remain available in
        // raw, File, Track and track-group projections.
        if (separator <= 0) return [];
        ReadOnlySpan<char> folder = filename[..separator];
        return combineDiscs ? AlbumFolder(folder) : folder;
    }

    /// <summary>The album folder a folder belongs to: a disc folder's parent, otherwise the folder itself.</summary>
    public static string AlbumFolder(string folder)
    {
        ReadOnlySpan<char> album = AlbumFolder(folder.AsSpan());
        return album.Length == folder.Length ? folder : album.ToString();
    }

    private static ReadOnlySpan<char> AlbumFolder(ReadOnlySpan<char> folder)
    {
        int parent = LastDirectorySeparator(folder);
        return parent > 0 && IsDiscOf(folder[(parent + 1)..], folder[..parent]) ? folder[..parent] : folder;
    }

    // A name with nothing but a disc number, or whose other words its parent has too: "Album (2CD)\CD1 - Album" or
    // "Album\Album CD1". Other text may be an album of its own, as in a box set. Runs for every search result,
    // so most names must not get past the first line.
    private static bool IsDiscOf(ReadOnlySpan<char> name, ReadOnlySpan<char> parent)
    {
        if (!name.ContainsAny(DiscWords)) return false;
        foreach (ValueMatch disc in DiscNumberRegex().EnumerateMatches(name))
        {
            string before = FileConditions.FuzzyPhrasePreprocess(name[..disc.Index].ToString());
            string after = FileConditions.FuzzyPhrasePreprocess(name[(disc.Index + disc.Length)..].ToString());
            if (before.Length > 0 && after.Length > 0) continue;
            if (before.Length + after.Length == 0) return true;
            string album = FileConditions.FuzzyPhrasePreprocess(parent[(LastDirectorySeparator(parent) + 1)..].ToString());
            if ($" {album} ".Contains($" {before}{after} ", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static int LastDirectorySeparator(ReadOnlySpan<char> path)
        => Math.Max(path.LastIndexOf('\\'), path.LastIndexOf('/'));

    private static void MergeChildDirectories(Dictionary<PeerPathKey, AlbumFolderBuilder> dirStructure)
    {
        var sortedKeys = dirStructure.Keys
            .OrderByDescending(k => k.RemotePath.Count(c => c is '\\' or '/'))
            .ThenBy(k => k.Username, StringComparer.Ordinal)
            .ThenBy(k => k.RemotePath, StringComparer.Ordinal)
            .ToList();
        var toRemove = new HashSet<PeerPathKey>();

        foreach (var key in sortedKeys)
        {
            if (toRemove.Contains(key)) continue;
            var parentKey = FindNearestExistingAncestor(key, dirStructure, toRemove);
            if (parentKey is not { } parent)
                continue;

            dirStructure[parent].AddRange(dirStructure[key]);
            toRemove.Add(key);
        }
        foreach (var key in toRemove)
            dirStructure.Remove(key);

    }

    private static PeerPathKey? FindNearestExistingAncestor(
        PeerPathKey key,
        Dictionary<PeerPathKey, AlbumFolderBuilder> dirStructure,
        HashSet<PeerPathKey> toRemove)
    {
        int slash = LastDirectorySeparator(key.RemotePath);
        while (slash > 0)
        {
            var parentKey = key with { RemotePath = key.RemotePath[..slash] };
            if (!toRemove.Contains(parentKey) && dirStructure.ContainsKey(parentKey))
                return parentKey;

            slash = LastDirectorySeparator(parentKey.RemotePath);
        }

        return null;
    }

    private sealed class AlbumFolderBuilder
    {
        public string Username { get; }
        public string FolderPath { get; }
        public List<AlbumFolderFile> Files { get; }
        public int MusicCount { get; private set; }
        public AlbumAudioQualityCoverage QualityCoverage { get; private set; }
        // Keep the winning rank and its original evaluated file together. A
        // consumer never needs to reconstruct evidence or index every candidate.
        public EvaluatedAlbumProjectionInput Best { get; private set; }
        private bool hasLockedFile;
        // The preferred quality flags that every track's own key carries.
        private uint qualityMetByEveryTrack = SearchProjectionSortKey.QualityPreferences;
        private EvaluatedAlbumProjectionInput? folderBest;
        public EvaluatedAlbumProjectionInput FolderBest => folderBest ??= BuildFolderBest();
        public ResultSorter.SortEntry GroupSortEntry => FolderBest.SortEntry;

        private EvaluatedAlbumProjectionInput BuildFolderBest()
        {
            // Any locked member makes the folder locked for preferences, even
            // when its best-quality track is public, and one track short of a
            // preferred quality leaves the folder short of it. Its coverage of the
            // necessary quality conditions ranks it ahead of its best track's own
            // criteria. Individual file facts stay unchanged. Membership and
            // coverage changes invalidate this small cached value.
            var file = (hasLockedFile ? Best.File.ForLockedFolder() : Best.File)
                .ForFolderQuality(qualityMetByEveryTrack).ForFolderCoverage(QualityCoverage);
            if (ReferenceEquals(file, Best.File)) return Best;
            var key = Best.SortEntry.Key with { Rank = file.SortKey, ConditionFacts = file.ConditionFacts };
            return Best with { SortEntry = Best.SortEntry with { Key = key }, File = file };
        }

        public AlbumFolderBuilder(
            string username,
            string folderPath,
            EvaluatedAlbumProjectionInput evaluated)
        {
            var file = new AlbumFolderFile(evaluated.File, Utils.IsMusicFile(evaluated.Input.Filename));
            Username = username;
            FolderPath = folderPath;
            // A peer-wide advertised count says nothing about this folder.
            // Grow from actual members instead of reserving it for every folder.
            Files = new List<AlbumFolderFile> { file };
            MusicCount = file.IsMusic ? 1 : 0;
            if (file.IsMusic) qualityMetByEveryTrack &= evaluated.File.SortKey.HighFlags;
            QualityCoverage = AlbumAudioQualityCoverage.Inactive(MusicCount);
            Best = evaluated;
            hasLockedFile = evaluated.Input.Visibility == SearchResultVisibility.Locked;
        }

        public void RefreshQualityCoverage(FileConditions conditions, ActiveAlbumTrackConditions activeQuality)
        {
            folderBest = null;
            QualityCoverage = AlbumQualityPolicy.Evaluate(
                Files.Where(file => file.IsMusic).Select(file => new ConditionFile(
                    file.Input.Filename,
                    file.Input.Length,
                    file.Input.BitRate,
                    file.Input.SampleRate,
                    file.Input.BitDepth)),
                conditions,
                activeQuality);
        }

        public void RefreshInactiveQualityCoverage()
        {
            folderBest = null;
            QualityCoverage = AlbumAudioQualityCoverage.Inactive(MusicCount);
        }

        private void AddGroupBest(EvaluatedAlbumProjectionInput evaluated)
        {
            if (ResultSorter.SortEntryComparer.Instance.Compare(evaluated.SortEntry, Best.SortEntry) < 0)
                Best = evaluated;
        }

        public void Add(EvaluatedAlbumProjectionInput evaluated)
        {
            var file = new AlbumFolderFile(evaluated.File, Utils.IsMusicFile(evaluated.Input.Filename));
            Files.Add(file);
            hasLockedFile |= evaluated.Input.Visibility == SearchResultVisibility.Locked;
            folderBest = null;
            if (file.IsMusic)
            {
                MusicCount++;
                qualityMetByEveryTrack &= evaluated.File.SortKey.HighFlags;
            }
            AddGroupBest(evaluated);
        }

        public void AddRange(AlbumFolderBuilder other)
        {
            Files.AddRange(other.Files);
            hasLockedFile |= other.hasLockedFile;
            qualityMetByEveryTrack &= other.qualityMetByEveryTrack;
            folderBest = null;
            AddGroupBest(other.Best);
            MusicCount += other.MusicCount;
        }
    }

    private sealed class AlbumFolderBuilderComparer : IComparer<AlbumFolderBuilder>
    {
        public static AlbumFolderBuilderComparer Instance { get; } = new();

        public int Compare(AlbumFolderBuilder? x, AlbumFolderBuilder? y)
        {
            if (ReferenceEquals(x, y))
                return 0;
            if (x == null)
                return 1;
            if (y == null)
                return -1;

            var (first, second) = (x.GroupSortEntry, y.GroupSortEntry);
            return SearchRelevanceOrder.CompareFolders(
                first.Key.Rank, first.Input.Sequence, x.Username, x.FolderPath,
                second.Key.Rank, second.Input.Sequence, y.Username, y.FolderPath);
        }

    }

    private readonly record struct AlbumFolderFile(
        ProjectedFileCandidate File,
        bool IsMusic)
    {
        public SearchProjectionInput Input => File.Input;
    }

    private sealed class AlbumFolderFileComparer : IComparer<AlbumFolderFile>
    {
        public static readonly AlbumFolderFileComparer Instance = new();

        private AlbumFolderFileComparer()
        {
        }

        public int Compare(AlbumFolderFile x, AlbumFolderFile y)
        {
            int comparison = y.IsMusic.CompareTo(x.IsMusic);
            return comparison != 0
                ? comparison
                : string.Compare(x.Input.Filename, y.Input.Filename, StringComparison.Ordinal);
        }
    }

    private static readonly SearchValues<string> DiscWords = SearchValues.Create(["cd", "disc", "disk"], StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"(?<![^\W_])(dis[ck]|cd)[\s._#-]*(\d{1,2}|one|two|three|four|i{1,3})(?![^\W_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DiscNumberRegex();
}
