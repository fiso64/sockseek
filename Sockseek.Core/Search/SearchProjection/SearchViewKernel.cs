using Sockseek.Api;
using System.Collections.Concurrent;
using Sockseek.Core.Jobs;
using Sockseek.Core.Models;
using Sockseek.Core.Settings;

namespace Sockseek.Core.Services;

/// <summary>What a kernel has consumed from its source, before projection.</summary>
public sealed record SearchSourceCounters(
    long PublicFileCount,
    long LockedFileCount,
    long PublicBytes,
    long LockedBytes);

public sealed record SearchViewProjectionDefinition(
    SearchViewProjectionKind Kind,
    SongQuery? SongQuery = null,
    AlbumQuery? AlbumQuery = null,
    bool IncludeFullResults = false,
    string? FilterText = null,
    SearchViewSortOrder SortOrder = SearchViewSortOrder.Relevance,
    IReadOnlyList<PeerFileIdentity>? KeepVisibleFiles = null)
{
    internal Func<SearchProjectionInput, bool> CreateFileFilter()
    {
        string? filter = FilterText?.Trim();
        var retained = Kind == SearchViewProjectionKind.GenericDirectories && filter?.Length > 0
            ? KeepVisibleFiles?.Select(file => new PeerPathKey(file.Username, file.Filename)).ToHashSet() : null;
        return input => MatchesFileInput(input, filter)
            || (retained?.Contains(new PeerPathKey(input.Username, input.Filename)) ?? false);
    }

    public static bool MatchesFileInput(SearchProjectionInput input, string? normalizedFilter)
    {
        ArgumentNullException.ThrowIfNull(input);
        return string.IsNullOrEmpty(normalizedFilter)
            || Utils.ContainsDisplayText(input.Username, normalizedFilter)
            || Utils.ContainsDisplayText(input.Filename, normalizedFilter);
    }

    public void Validate()
    {
        if (Kind is SearchViewProjectionKind.Files or SearchViewProjectionKind.GenericDirectories
            && SongQuery == null)
            throw new ArgumentException("A file-based Search View requires a song query.");
        if (Kind is SearchViewProjectionKind.AlbumDirectories or SearchViewProjectionKind.AlbumGroups
            && AlbumQuery == null)
            throw new ArgumentException("An album Search View requires an album query.");
        if (Kind == SearchViewProjectionKind.TrackGroups && SongQuery == null)
            throw new ArgumentException("An track-group Search View requires a song query.");
        bool validOrder = Kind switch
        {
            SearchViewProjectionKind.Files or SearchViewProjectionKind.AlbumDirectories =>
                SortOrder is SearchViewSortOrder.Relevance
                    or SearchViewSortOrder.UploadSpeed
                    or SearchViewSortOrder.QueueDepth
                    or SearchViewSortOrder.ItemSizeAscending
                    or SearchViewSortOrder.ItemSizeDescending,
            SearchViewProjectionKind.GenericDirectories =>
                SortOrder is SearchViewSortOrder.Relevance
                    or SearchViewSortOrder.UploadSpeed
                    or SearchViewSortOrder.DirectorySizeAscending
                    or SearchViewSortOrder.DirectorySizeDescending
                    or SearchViewSortOrder.FileCountAscending
                    or SearchViewSortOrder.FileCountDescending
                    or SearchViewSortOrder.DirectoryNameAscending
                    or SearchViewSortOrder.DirectoryNameDescending,
            SearchViewProjectionKind.TrackGroups or SearchViewProjectionKind.AlbumGroups =>
                SortOrder == SearchViewSortOrder.Relevance,
            _ => false,
        };
        if (!validOrder)
            throw new ArgumentException($"Sort order '{SortOrder}' is not available for {Kind}.");
    }
}

// TODO: Think about whether conditions and ranking should consider retrieved files. This is not
// necessarily wrong as it is. In the album modes only the search's own results decide which folders
// are shown, their rank, their tier and their size and file count sorts. So a folder that exceeds the
// maximum track count once retrieved stays, which is wanted: it must not disappear as its contents
// load. But it also stays when the maximum is lowered to a count it is known to exceed, and nothing
// marks it. Every text filter change builds a new view, so checking it there would hide it on typing.
// File Search differs: retrieved files must pass the file conditions to be listed, and with a text
// filter the matching ones count as results, so there they do affect ranking.
/// <summary>A folder found by a search, with the files its peer listed in it when it was retrieved later.</summary>
/// <param name="PeerObservation">One of the folder's search results, for what the peer reported about itself.</param>
public record RetrievedSearchDirectory(PeerDirectorySnapshot Snapshot, SearchProjectionInput PeerObservation)
{
    /// <summary>The files as search results, numbered from the one after <paramref name="sequence"/>.</summary>
    public IEnumerable<SearchProjectionInput> Inputs(long sequence)
        => Snapshot.Files.Select((file, index) => new SearchProjectionInput(
            checked(sequence + index + 1),
            PeerObservation.Revision,
            file.Username,
            Snapshot.Files.Count,
            file.Filename,
            file.Size ?? -1,
            file.BitRate,
            file.BitDepth,
            file.SampleRate,
            file.Length,
            file.Extension ?? string.Empty,
            PeerObservation.UploadSpeed,
            PeerObservation.HasFreeUploadSlot,
            PeerObservation.ObservedAtUtc,
            PeerObservation.QueueLength,
            SearchResultVisibility.Public));
}

public sealed record SearchViewProjectedDirectory(
    PeerDirectoryIdentity Directory,
    long PublicMatchingFileCount,
    long LockedMatchingFileCount,
    long PublicMatchingBytes,
    long LockedMatchingBytes,
    long PreferredMatchingFileCount,
    ProjectedFileCandidate BestChild,
    IReadOnlyList<ProjectedFileCandidate> NewChildren,
    bool IsFullyRetrieved = false,
    long? RetrievedFileCount = null,
    long? RetrievedBytes = null,
    IReadOnlyList<PeerDirectoryIdentity>? AbsorbedDirectories = null);

public sealed record SearchViewKernelUpdate(
    int SourceRevision,
    long ConsumedSequence,
    bool IsComplete,
    SearchSourceCounters Counters,
    IReadOnlyList<ProjectedFileCandidate> ChangedFiles,
    // Peer totals include filtered inputs, without carrying their file graphs
    // through publication or retaining them between counter-only updates.
    IReadOnlyList<string>? ObservedUsernames = null,
    IReadOnlyList<SearchViewProjectedDirectory>? ChangedDirectories = null,
    IReadOnlyList<PeerDirectoryIdentity>? RemovedDirectories = null,
    IReadOnlyList<SearchViewProjectedTrackGroup>? ChangedTrackGroups = null,
    IReadOnlyList<SearchViewProjectedAlbumGroup>? ChangedAlbumGroups = null,
    IReadOnlyList<PeerDirectoryIdentity>? RemovedAlbumGroups = null,
    IReadOnlyList<SearchProjectionInput>? FilteredFiles = null)
{
    public bool HasProjectionChanges => ChangedFiles.Count > 0
        || FilteredFiles is { Count: > 0 }
        || (ChangedDirectories?.Count ?? 0) > 0
        || (RemovedDirectories?.Count ?? 0) > 0
        || (ChangedTrackGroups?.Count ?? 0) > 0
        || (ChangedAlbumGroups?.Count ?? 0) > 0
        || (RemovedAlbumGroups?.Count ?? 0) > 0;
}

public sealed record SearchViewKernelSnapshot(
    int SourceRevision,
    long ConsumedSequence,
    bool IsComplete,
    SearchSourceCounters Counters,
    IReadOnlyList<ProjectedFileCandidate> Files,
    IReadOnlyList<SearchViewProjectedDirectory>? Directories = null,
    IReadOnlyList<SearchViewProjectedTrackGroup>? TrackGroups = null,
    IReadOnlyList<SearchViewProjectedAlbumGroup>? AlbumGroups = null);

/// <summary>
/// Storage-neutral incremental file-view owner. Live batches and retained
/// history both enter through <see cref="Apply"/>; completion only publishes
/// completeness and never switches to a second projection implementation.
/// </summary>
public sealed class SearchViewKernel
{
    private readonly object gate = new();
    private readonly IncrementalResultSorter? sorter;
    private readonly IncrementalAlbumFolderProjector? albumFolderProjector;
    private readonly IncrementalTrackGroupProjector? trackGroupProjector;
    private readonly IncrementalAlbumGroupProjector? albumGroupProjector;
    private readonly SearchViewProjectionKind projectionKind;
    private readonly string? filterText;
    private readonly Func<SearchProjectionInput, bool> fileFilter;
    private readonly Dictionary<PeerPathKey, DirectoryState> directories = [];
    private readonly Dictionary<string, SortedSet<string>> directoryPathsByPeer =
        new(StringComparer.Ordinal);
    private readonly Dictionary<PeerPathKey, SearchViewProjectedDirectory> albumDirectories = [];
    private readonly Dictionary<PeerPathKey, HashSet<(
        PeerPathKey Path,
        SearchResultVisibility Visibility)>> albumDirectoryChildren = [];
    // Apply admits unique, ordered source sequences. All references to a frozen
    // file retain that sequence, even when its folder disappears or is absorbed.
    // Restoring directory links must not republish its immutable file facts.
    private readonly HashSet<long> publishedAlbumSequences = [];
    private readonly Dictionary<int, SearchViewProjectedAlbumGroup> visibleAlbumGroups = [];
    private readonly Dictionary<PeerDirectoryIdentity, int> visibleAlbumGroupIdentities = [];
    private readonly HashSet<int> visibleTrackGroupIndexes = [];
    // A text filter also looks in retrieved folders. An album view shows those holding a match; a file
    // view lists the matching files, which the first Apply projects ahead of the results.
    private readonly HashSet<PeerPathKey> matchingRetrievedFolders = [];
    private SearchProjectionInput[] unprojectedRetrievedFiles = [];
    private readonly HashSet<PeerPathKey> projectedRetrievedFiles = [];
    private long publicFileCount;
    private long lockedFileCount;
    private long publicBytes;
    private long lockedBytes;
    private long consumedSequence;
    private int sourceRevision;
    private bool isComplete;

    public long ConsumedSequence { get { lock (gate) return consumedSequence; } }

    public SearchViewKernel(
        FileSearchProjection projection,
        SearchSettings settings,
        IReadOnlyDictionary<string, int>? peerFailureSnapshot = null,
        bool retainProjectedRows = true,
        bool deduplicateInputs = true)
        : this(
            new SearchViewProjectionDefinition(
                SearchViewProjectionKind.Files,
                projection?.Query,
                IncludeFullResults: projection?.IncludeFullResults ?? false),
            settings,
            peerFailureSnapshot,
            retainProjectedRows,
            deduplicateInputs)
    {
        ArgumentNullException.ThrowIfNull(projection);
    }

    public SearchViewKernel(
        SearchViewProjectionDefinition projection,
        SearchSettings settings,
        IReadOnlyDictionary<string, int>? peerFailureSnapshot = null,
        bool retainProjectedRows = true,
        bool deduplicateInputs = true,
        IReadOnlyList<RetrievedSearchDirectory>? retrievedDirectories = null)
    {
        ArgumentNullException.ThrowIfNull(projection);
        projection.Validate();
        ArgumentNullException.ThrowIfNull(settings);
        projectionKind = projection.Kind;
        fileFilter = projection.CreateFileFilter();
        filterText = string.IsNullOrWhiteSpace(projection.FilterText)
            ? null : projection.FilterText.Trim();
        if (projectionKind is not (SearchViewProjectionKind.Files
            or SearchViewProjectionKind.GenericDirectories
            or SearchViewProjectionKind.AlbumDirectories
            or SearchViewProjectionKind.TrackGroups
            or SearchViewProjectionKind.AlbumGroups))
            throw new NotSupportedException($"Search View projection '{projectionKind}' is not implemented yet.");
        var peerFailures = peerFailureSnapshot == null
            ? new ConcurrentDictionary<string, int>()
            : new ConcurrentDictionary<string, int>(
                peerFailureSnapshot,
                StringComparer.Ordinal);
        if (projectionKind is SearchViewProjectionKind.AlbumDirectories
            or SearchViewProjectionKind.AlbumGroups)
        {
            albumFolderProjector = new IncrementalAlbumFolderProjector(
                projection.AlbumQuery!,
                SettingsCloner.Clone(settings),
                peerFailures,
                ignoreStringSortConditions:
                    projectionKind == SearchViewProjectionKind.AlbumGroups,
                sortMode: projectionKind == SearchViewProjectionKind.AlbumGroups
                    ? FolderSortMode.DeterministicUnranked
                    : FolderSortMode.AlbumRanked);
            if (projectionKind == SearchViewProjectionKind.AlbumGroups)
            {
                albumGroupProjector = new IncrementalAlbumGroupProjector(
                    projection.AlbumQuery!,
                    SettingsCloner.Clone(settings));
            }
        }
        else if (projectionKind == SearchViewProjectionKind.TrackGroups)
        {
            trackGroupProjector = new IncrementalTrackGroupProjector(
                projection.SongQuery!,
                SettingsCloner.Clone(settings),
                peerFailures,
                filterText);
        }
        else
        {
            sorter = new IncrementalResultSorter(
                projection.SongQuery!,
                SettingsCloner.Clone(settings),
                peerFailures,
                requireFileSatisfies: !projection.IncludeFullResults,
                retainProjectedRows: projectionKind == SearchViewProjectionKind.Files
                    && retainProjectedRows,
                // Durable raw admission already owns exact duplicate rejection.
                // Avoid retaining another result-sized identity set in daemon views.
                deduplicateInputs: deduplicateInputs);
        }
        if (filterText == null || retrievedDirectories is not { Count: > 0 })
            return;
        if (albumFolderProjector != null)
            matchingRetrievedFolders.UnionWith(retrievedDirectories
                .Where(directory => directory.Snapshot.Files.Any(file => ContainsFilter(file.Filename)))
                .Select(directory => new PeerPathKey(directory.Snapshot.Identity.Username, directory.Snapshot.Identity.FolderPath)));
        else if (projectionKind == SearchViewProjectionKind.GenericDirectories)
            unprojectedRetrievedFiles = retrievedDirectories
                .SelectMany(directory => directory.Inputs(directory.PeerObservation.Sequence - 1))
                .DistinctBy(file => new PeerPathKey(file.Username, file.Filename))
                .ToArray();
    }

    public SearchViewKernelUpdate Apply(
        IEnumerable<SearchProjectionInput> inputs,
        int sourceRevision,
        bool isComplete)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        lock (gate)
        {
            if (sourceRevision < this.sourceRevision)
                throw new ArgumentOutOfRangeException(
                    nameof(sourceRevision),
                    "A search view source revision cannot regress.");
            if (this.isComplete && !isComplete)
                throw new InvalidOperationException("A completed search view cannot become live again.");

            var fresh = new List<SearchProjectionInput>();
            long nextSequence = consumedSequence;
            foreach (SearchProjectionInput input in inputs)
            {
                if (input.Sequence <= consumedSequence)
                    continue;
                if (input.Sequence <= nextSequence)
                    throw new InvalidDataException(
                        "Fresh search-view inputs must be strictly ordered by sequence.");
                nextSequence = input.Sequence;
                fresh.Add(input);
            }
            foreach (SearchProjectionInput input in fresh)
            {
                long bytes = Math.Max(0, input.Size);
                if (input.Visibility == SearchResultVisibility.Locked)
                {
                    lockedFileCount++;
                    lockedBytes = checked(lockedBytes + bytes);
                }
                else
                {
                    publicFileCount++;
                    publicBytes = checked(publicBytes + bytes);
                }
            }
            consumedSequence = nextSequence;

            List<SearchProjectionInput>? filteredFiles = null;
            IReadOnlyList<ProjectedFileCandidate> changed;
            IReadOnlyList<SearchViewProjectedDirectory>? changedDirectories = null;
            IReadOnlyList<PeerDirectoryIdentity>? removedDirectories = null;
            IReadOnlyList<SearchViewProjectedTrackGroup>? changedTrackGroups = null;
            IReadOnlyList<SearchViewProjectedAlbumGroup>? changedAlbumGroups = null;
            IReadOnlyList<PeerDirectoryIdentity>? removedAlbumGroups = null;
            if (projectionKind == SearchViewProjectionKind.AlbumGroups)
            {
                AlbumFolderProjectionChanges albumChanges = albumFolderProjector!
                    .AddRangeAndGetChanges(fresh);
                // Touched roots retain their admission order. Group changes can
                // also reveal/retire untouched folders when greedy buckets regroup.
                var affectedFolders = albumChanges.Added.Concat(albumChanges.Updated)
                    .Select(folder => new PeerPathKey(folder.Username, folder.FolderPath)).ToHashSet();
                AlbumGroupsSearchViewChanges groupChanges = albumGroupProjector!
                    .ApplyChangesForSearchView(albumChanges);
                (changedAlbumGroups, removedAlbumGroups) = ApplyAlbumGroups(
                    groupChanges.AffectedGroupIndexes, affectedFolders);
                (changedDirectories, removedDirectories) = ApplyVisibleAlbumGroupDirectories(affectedFolders);
                changed = NewAlbumFiles(changedDirectories);
            }
            else if (projectionKind == SearchViewProjectionKind.TrackGroups)
            {
                var groupChanges = trackGroupProjector!
                    .AddRangeForSearchView(fresh);
                var changedVisible = new List<SearchViewProjectedTrackGroup>();
                var changedFiles = new List<ProjectedFileCandidate>();
                foreach (SearchViewProjectedTrackGroup change in groupChanges)
                {
                    bool alreadyVisible = visibleTrackGroupIndexes.Contains(change.Index);
                    // A late filename match may reveal a group that was already
                    // eligible upstream. Include its earlier options as well.
                    SearchViewProjectedTrackGroup group = alreadyVisible
                        ? change
                        : trackGroupProjector.SnapshotGroupForSearchView(change.Index);
                    if (!alreadyVisible) visibleTrackGroupIndexes.Add(group.Index);
                    changedFiles.AddRange(group.NewOptions);
                    changedVisible.Add(group);
                }
                // A newly visible group supplies its complete retained options;
                // later changes supply just additions. Unpublished candidates
                // stay in their bucket, without writing unusable View rows.
                changed = changedFiles;
                changedTrackGroups = changedVisible;
            }
            else if (projectionKind == SearchViewProjectionKind.AlbumDirectories)
            {
                AlbumFolderProjectionChanges albumChanges = albumFolderProjector!
                    .AddRangeAndGetChanges(fresh);
                (changedDirectories, removedDirectories) = ApplyAlbumDirectories(
                    albumChanges.Added.Concat(albumChanges.Updated),
                    albumChanges.Removed.Select(folder => folder.DirectoryIdentity));
                changed = NewAlbumFiles(changedDirectories);
            }
            else
            {
                bool keepFiltered = projectionKind == SearchViewProjectionKind.GenericDirectories && filterText != null;
                bool Visible(SearchProjectionInput input)
                {
                    if (fileFilter(input))
                        return input.Visibility != SearchResultVisibility.Public
                            || !projectedRetrievedFiles.Contains(new(input.Username, input.Filename));
                    if (keepFiltered && input.Visibility == SearchResultVisibility.Public && sorter!.WouldProject(input))
                        (filteredFiles ??= []).Add(input);
                    return false;
                }
                IReadOnlyList<ProjectedFileCandidate> retrieved = [];
                if (unprojectedRetrievedFiles.Length > 0)
                {
                    // Only files that pass the conditions stand in for the search's own results.
                    retrieved = sorter!.AddRangeAndGetProjected(unprojectedRetrievedFiles.Where(Visible));
                    projectedRetrievedFiles.UnionWith(retrieved.Select(file => new PeerPathKey(file.Input.Username, file.Input.Filename)));
                    unprojectedRetrievedFiles = [];
                }
                changed = sorter!.AddRangeAndGetProjected(fresh.Where(Visible));
                if (retrieved.Count > 0) changed = [.. retrieved, .. changed];
                if (projectionKind == SearchViewProjectionKind.GenericDirectories)
                    (changedDirectories, removedDirectories) = ApplyDirectories(changed);
            }
            this.sourceRevision = sourceRevision;
            this.isComplete = isComplete;
            return new SearchViewKernelUpdate(
                sourceRevision,
                consumedSequence,
                isComplete,
                Counters(),
                changed,
                fresh.Select(input => input.Username).Distinct(StringComparer.Ordinal).ToArray(),
                changedDirectories,
                removedDirectories,
                changedTrackGroups,
                changedAlbumGroups,
                removedAlbumGroups, filteredFiles);
        }
    }

    public SearchViewKernelSnapshot Snapshot()
    {
        lock (gate)
        {
            IReadOnlyList<ProjectedFileCandidate> files = projectionKind == SearchViewProjectionKind.Files
                ? sorter!.SnapshotProjectedFiles()
                : [];
            return new(
                sourceRevision,
                consumedSequence,
                isComplete,
                Counters(),
                files,
                projectionKind switch
                {
                    SearchViewProjectionKind.GenericDirectories
                        => directories.Values.Select(state => state.Snapshot([])).ToArray(),
                    SearchViewProjectionKind.AlbumDirectories
                        => albumDirectories.Values.ToArray(),
                    _ => null,
                },
                projectionKind == SearchViewProjectionKind.TrackGroups
                    ? trackGroupProjector!.SnapshotForSearchView()
                    : null,
                projectionKind == SearchViewProjectionKind.AlbumGroups
                    ? albumGroupProjector!.SnapshotForSearchView()
                        .Where(MatchesAlbumGroup).ToArray()
                    : null);
        }
    }

    private SearchSourceCounters Counters()
        => new(publicFileCount, lockedFileCount, publicBytes, lockedBytes);

    private bool ContainsFilter(string? value)
        => filterText != null
            && value != null && Utils.ContainsDisplayText(value, filterText);

    private bool MatchesAlbumFolder(AlbumFolder folder)
        => filterText == null
            || ContainsFilter(folder.Username)
            || ContainsFilter(folder.FolderPath)
            || (folder.ProjectionFiles ?? throw new InvalidDataException("A search folder has no projection facts."))
                .Any(file => ContainsFilter(file.Input.Filename))
            || matchingRetrievedFolders.Contains(new(folder.Username, folder.FolderPath));

    private bool MatchesAlbumGroup(SearchViewProjectedAlbumGroup group)
        => filterText == null
            || ContainsFilter(group.Query.Artist)
            || ContainsFilter(group.Query.Album)
            || group.Options.Any(MatchesAlbumFolder);

    // A generic card root must itself have a direct hit. Sibling subfolders
    // stay separate until that ancestor arrives; the store reparents old
    // memberships at the new revision without retaining child files here.
    private (
        IReadOnlyList<SearchViewProjectedDirectory> Changed,
        IReadOnlyList<PeerDirectoryIdentity> Removed) ApplyDirectories(
        IReadOnlyList<ProjectedFileCandidate> changed)
    {
        var touched = new Dictionary<PeerPathKey, List<ProjectedFileCandidate>>();
        var absorbed = new Dictionary<PeerPathKey, List<PeerDirectoryIdentity>>();
        var newRoots = new HashSet<PeerPathKey>();
        var removed = new List<PeerDirectoryIdentity>();
        foreach (ProjectedFileCandidate file in changed)
        {
            string directoryPath = RemoteContainingDirectory(file.Input.Filename);
            if (directoryPath.Length == 0 && file.Input.Filename.IndexOfAny(['\\', '/']) >= 0)
                continue;
            string username = file.Input.Username;
            var key = FindDirectoryRoot(username, directoryPath);
            if (key == null)
            {
                key = new PeerPathKey(username, directoryPath);
                var state = new DirectoryState(new PeerDirectoryIdentity(username, directoryPath));
                if (!directoryPathsByPeer.TryGetValue(username, out SortedSet<string>? paths))
                {
                    paths = new SortedSet<string>(StringComparer.Ordinal);
                    directoryPathsByPeer.Add(username, paths);
                }
                string? upperBound = PrefixUpperBound(directoryPath);
                IEnumerable<string> candidates = directoryPath.Length == 0 ? [] : upperBound == null
                    ? paths
                    : paths.GetViewBetween(directoryPath, upperBound);
                foreach (string descendant in candidates
                    .Where(path => IsRemoteDescendant(path, directoryPath)).ToArray())
                {
                    var descendantKey = new PeerPathKey(username, descendant);
                    state.Absorb(directories[descendantKey]);
                    directories.Remove(descendantKey);
                    paths.Remove(descendant);
                    if (touched.Remove(descendantKey, out List<ProjectedFileCandidate>? children))
                    {
                        if (!touched.TryGetValue(key.Value, out List<ProjectedFileCandidate>? moved))
                            touched.Add(key.Value, moved = []);
                        moved.AddRange(children);
                    }
                    if (absorbed.Remove(descendantKey, out List<PeerDirectoryIdentity>? prior))
                    {
                        if (!absorbed.TryGetValue(key.Value, out List<PeerDirectoryIdentity>? moved))
                            absorbed.Add(key.Value, moved = []);
                        moved.AddRange(prior);
                    }
                    if (!newRoots.Remove(descendantKey))
                    {
                        removed.Add(new PeerDirectoryIdentity(username, descendant));
                        if (!absorbed.TryGetValue(key.Value, out List<PeerDirectoryIdentity>? moved))
                            absorbed.Add(key.Value, moved = []);
                        moved.Add(new PeerDirectoryIdentity(username, descendant));
                    }
                }
                directories.Add(key.Value, state);
                paths.Add(directoryPath);
                newRoots.Add(key.Value);
            }
            directories[key.Value].Add(file);
            if (!touched.TryGetValue(key.Value, out List<ProjectedFileCandidate>? newChildren))
            {
                newChildren = [];
                touched.Add(key.Value, newChildren);
            }
            newChildren.Add(file);
        }
        return (
            touched.Select(pair => directories[pair.Key].Snapshot(
                pair.Value,
                absorbed.TryGetValue(pair.Key, out List<PeerDirectoryIdentity>? identities)
                    ? identities : [])).ToArray(),
            removed);
    }

    private PeerPathKey? FindDirectoryRoot(string username, string path)
    {
        var exact = new PeerPathKey(username, path);
        if (directories.ContainsKey(exact)) return exact;
        for (int separator = 0; separator < path.Length; separator++)
        {
            if (separator == 0 || path[separator] is not ('\\' or '/')) continue;
            var ancestor = new PeerPathKey(username, path[..separator]);
            if (directories.ContainsKey(ancestor)) return ancestor;
        }
        return null;
    }

    private static bool IsRemoteDescendant(string candidate, string root)
        => candidate.Length > root.Length
            && candidate.StartsWith(root, StringComparison.Ordinal)
            && candidate[root.Length] is '\\' or '/';

    private static string? PrefixUpperBound(string prefix)
    {
        for (int index = prefix.Length - 1; index >= 0; index--)
        {
            if (prefix[index] == char.MaxValue) continue;
            return prefix[..index] + (char)(prefix[index] + 1);
        }
        return null;
    }

    private (
        IReadOnlyList<SearchViewProjectedDirectory> Changed,
        IReadOnlyList<PeerDirectoryIdentity> Removed) ApplyAlbumDirectories(
        IEnumerable<AlbumFolder> changedFolders,
        IEnumerable<PeerDirectoryIdentity> removedFolders)
    {
        var changed = new List<SearchViewProjectedDirectory>();
        var removed = new List<PeerDirectoryIdentity>();
        foreach (PeerDirectoryIdentity directory in removedFolders)
            RemoveAlbumDirectory(directory, removed);
        foreach (AlbumFolder folder in changedFolders)
        {
            // Visibility belongs to this directory owner. Only changed folders
            // need checking; do not rescan/copy the complete folder snapshot or
            // maintain a second map of the same visible membership.
            if (projectionKind == SearchViewProjectionKind.AlbumDirectories && !MatchesAlbumFolder(folder))
            {
                RemoveAlbumDirectory(folder.DirectoryIdentity, removed);
                continue;
            }
            var directoryKey = new PeerPathKey(folder.Username, folder.FolderPath);
            IReadOnlyList<ProjectedFileCandidate> currentFiles = folder.ProjectionFiles
                ?? throw new InvalidDataException("A search folder has no projection facts.");
            IReadOnlyList<ProjectedFileCandidate> newChildren;
            if (!albumDirectoryChildren.TryGetValue(directoryKey, out var currentKeys))
            {
                currentKeys = new(currentFiles.Count);
                foreach (ProjectedFileCandidate file in currentFiles)
                    currentKeys.Add((new(file.Input.Username, file.Input.Filename), file.Input.Visibility));
                newChildren = currentFiles;
            }
            else
            {
                // The folder projector only appends facts to a surviving root.
                // Absorbed/rejected roots retire their entire set below; reusing
                // this owner avoids copying the growing prefix on every update.
                var added = new List<ProjectedFileCandidate>();
                foreach (ProjectedFileCandidate file in currentFiles)
                    if (currentKeys.Add((new(file.Input.Username, file.Input.Filename), file.Input.Visibility)))
                        added.Add(file);
                newChildren = added;
            }
            ProjectedFileCandidate best = folder.BestProjectionFile
                ?? throw new InvalidDataException("An album directory has no retained best-child evidence.");
            long publicCount = 0;
            long lockedCount = 0;
            long publicSize = 0;
            long lockedSize = 0;
            long preferred = 0;
            foreach (ProjectedFileCandidate file in currentFiles)
            {
                long size = Math.Max(0, file.Input.Size);
                if (file.ConditionFacts.PreferenceTier == SearchPreferenceTier.Preferred) preferred++;
                if (file.Input.Visibility == SearchResultVisibility.Locked)
                {
                    lockedCount++;
                    lockedSize = checked(lockedSize + size);
                }
                else
                {
                    publicCount++;
                    publicSize = checked(publicSize + size);
                }
            }
            var projectedDirectory = new SearchViewProjectedDirectory(
                folder.DirectoryIdentity,
                publicCount,
                lockedCount,
                publicSize,
                lockedSize,
                preferred,
                best,
                newChildren,
                folder.IsFullyRetrieved,
                folder.IsFullyRetrieved ? currentFiles.Count : null,
                folder.IsFullyRetrieved
                    ? currentFiles.Sum(file => Math.Max(0, file.Input.Size))
                    : null);
            albumDirectories[directoryKey] = projectedDirectory;
            albumDirectoryChildren[directoryKey] = currentKeys;
            changed.Add(projectedDirectory);
        }

        return (changed, removed);
    }

    private void RemoveAlbumDirectory(PeerDirectoryIdentity directory, List<PeerDirectoryIdentity> removed)
    {
        var key = new PeerPathKey(directory.Username, directory.FolderPath);
        if (!albumDirectories.Remove(key)) return;
        albumDirectoryChildren.Remove(key);
        removed.Add(directory);
    }

    private (
        IReadOnlyList<SearchViewProjectedDirectory> Changed,
        IReadOnlyList<PeerDirectoryIdentity> Removed) ApplyVisibleAlbumGroupDirectories(
        IEnumerable<PeerPathKey> affectedFolders)
    {
        var changed = new List<AlbumFolder>();
        var removed = new List<PeerDirectoryIdentity>();
        foreach (PeerPathKey key in affectedFolders)
        {
            if (albumGroupProjector!.FindFolderForSearchView(key) is { } current
                && visibleAlbumGroups.ContainsKey(current.GroupIndex))
            {
                // A surviving root only appends immutable facts. Unchanged
                // options need no directory rewrite when other peers arrive.
                if (!albumDirectories.TryGetValue(key, out var prior)
                    || prior.PublicMatchingFileCount + prior.LockedMatchingFileCount
                        != current.Folder.ProjectionFiles!.Count)
                    changed.Add(current.Folder);
            }
            else if (albumDirectories.TryGetValue(key, out var prior))
                removed.Add(prior.Directory);
        }
        return ApplyAlbumDirectories(changed, removed);
    }

    private IReadOnlyList<ProjectedFileCandidate> NewAlbumFiles(
        IReadOnlyList<SearchViewProjectedDirectory> directories)
    {
        var files = new List<ProjectedFileCandidate>();
        foreach (var directory in directories)
            foreach (var file in directory.NewChildren)
                if (publishedAlbumSequences.Add(file.Input.Sequence))
                    files.Add(file);
        return files;
    }

    private (
        IReadOnlyList<SearchViewProjectedAlbumGroup> Changed,
        IReadOnlyList<PeerDirectoryIdentity> Removed) ApplyAlbumGroups(
        IReadOnlyList<int> affectedIndexes,
        HashSet<PeerPathKey> affectedFolders)
    {
        var changed = new List<SearchViewProjectedAlbumGroup>();
        var removed = new List<PeerDirectoryIdentity>();
        foreach (int index in affectedIndexes)
        {
            visibleAlbumGroups.TryGetValue(index, out var previous);
            SearchViewProjectedAlbumGroup? group = albumGroupProjector!
                .SnapshotGroupForSearchView(index);
            if (group != null && !MatchesAlbumGroup(group))
                group = null;
            if (previous != null)
            {
                foreach (AlbumFolder folder in previous.Options)
                    affectedFolders.Add(new(folder.Username, folder.FolderPath));
                visibleAlbumGroups.Remove(index);
                int priorIdentityCount = visibleAlbumGroupIdentities[previous.StableIdentity];
                if (priorIdentityCount == 1)
                    visibleAlbumGroupIdentities.Remove(previous.StableIdentity);
                else
                    visibleAlbumGroupIdentities[previous.StableIdentity] = priorIdentityCount - 1;
            }
            if (group == null)
            {
                if (previous != null)
                    removed.Add(previous.StableIdentity);
                continue;
            }

            foreach (AlbumFolder folder in group.Options)
                affectedFolders.Add(new(folder.Username, folder.FolderPath));
            // Retain the immutable publication itself: its old membership is
            // needed when a later change hides or regroups untouched options.
            visibleAlbumGroups[index] = group;
            visibleAlbumGroupIdentities[group.StableIdentity] =
                visibleAlbumGroupIdentities.GetValueOrDefault(group.StableIdentity) + 1;
            if (previous == null
                || previous.StableIdentity != group.StableIdentity
                || !SameAlbumGroupMembership(previous, group))
            {
                if (previous != null && previous.StableIdentity != group.StableIdentity)
                    removed.Add(previous.StableIdentity);
                changed.Add(group);
            }
        }
        return (changed
            .OrderByDescending(group => group.ShareCount)
            .ThenBy(group => group.Index)
            .ToArray(), removed
            .Where(identity => !visibleAlbumGroupIdentities.ContainsKey(identity))
            .Distinct()
            .ToArray());
    }

    private static bool SameAlbumGroupMembership(
        SearchViewProjectedAlbumGroup left,
        SearchViewProjectedAlbumGroup right)
    {
        if (left.ShareCount != right.ShareCount
            || left.SelectableOptionCount != right.SelectableOptionCount
            || left.Representative.Username != right.Representative.Username
            || left.Representative.FolderPath != right.Representative.FolderPath
            || (left.Query.Artist ?? "") != (right.Query.Artist ?? "")
            || (left.Query.Album ?? "") != (right.Query.Album ?? "")
            || (left.Query.SearchHint ?? "") != (right.Query.SearchHint ?? "")
            || left.Options.Count != right.Options.Count)
            return false;
        for (int index = 0; index < left.Options.Count; index++)
            if (left.Options[index].Username != right.Options[index].Username
                || left.Options[index].FolderPath != right.Options[index].FolderPath)
                return false;
        return true;
    }

    private static string RemoteContainingDirectory(string filename)
    {
        int separator = Math.Max(
            filename.LastIndexOf('\\'),
            filename.LastIndexOf('/'));
        return separator <= 0 ? "" : filename[..separator];
    }

    private sealed class DirectoryState(PeerDirectoryIdentity directory)
    {
        private ProjectedFileCandidate? best;
        private long publicCount;
        private long lockedCount;
        private long publicBytes;
        private long lockedBytes;
        private long preferredCount;

        public void Add(ProjectedFileCandidate file)
        {
            if (file.ConditionFacts.PreferenceTier == SearchPreferenceTier.Preferred) preferredCount++;
            if (file.Input.Visibility == SearchResultVisibility.Locked)
            {
                lockedCount++;
                lockedBytes = checked(lockedBytes + Math.Max(0, file.Input.Size));
            }
            else
            {
                publicCount++;
                publicBytes = checked(publicBytes + Math.Max(0, file.Input.Size));
            }
            if (best == null || SearchRelevanceOrder.CompareFiles(
                    file.SortKey, file.Input.Sequence, best.SortKey, best.Input.Sequence) < 0)
                best = file;
        }

        public void Absorb(DirectoryState child)
        {
            publicCount = checked(publicCount + child.publicCount);
            lockedCount = checked(lockedCount + child.lockedCount);
            publicBytes = checked(publicBytes + child.publicBytes);
            lockedBytes = checked(lockedBytes + child.lockedBytes);
            preferredCount = checked(preferredCount + child.preferredCount);
            if (child.best != null
                && (best == null || SearchRelevanceOrder.CompareFiles(
                    child.best.SortKey, child.best.Input.Sequence, best.SortKey, best.Input.Sequence) < 0))
                best = child.best;
        }

        public SearchViewProjectedDirectory Snapshot(
            IReadOnlyList<ProjectedFileCandidate> newChildren,
            IReadOnlyList<PeerDirectoryIdentity>? absorbedDirectories = null)
            => new(
                directory,
                publicCount,
                lockedCount,
                publicBytes,
                lockedBytes,
                preferredCount,
                (lockedCount > 0 ? best?.ForLockedFolder() : best)
                    ?? throw new InvalidOperationException("A projected directory has no best child."),
                newChildren,
                AbsorbedDirectories: absorbedDirectories);
    }
}
