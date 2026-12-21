using Sockseek.Api;
using static Sockseek.Server.Planning.SearchViewCache;
using Sockseek.Core.Models;
using Sockseek.Core.Services;

namespace Sockseek.Server.Planning;

public sealed partial class SearchViewSnapshot
{
    internal static SearchViewCommitItem? TopItem(SearchViewSnapshot snapshot, SearchViewProjectionKind projection, string key)
        => projection switch
        {
            SearchViewProjectionKind.Files when snapshot.Files.TryGetValue(key, out var row) => new(key, row.Value, null),
            SearchViewProjectionKind.GenericDirectories or SearchViewProjectionKind.AlbumDirectories when snapshot.Directories.TryGetValue(key, out var row)
                => new(key, null, row.Value),
            SearchViewProjectionKind.TrackGroups when snapshot.Tracks.TryGetValue(key, out var row) => new(key, null, null, row.Value),
            SearchViewProjectionKind.AlbumGroups when snapshot.Albums.TryGetValue(key, out var row)
                => new(key, null, null, null, Album(snapshot, row)),
            _ => null,
        };

    internal static IEnumerable<string> TopRefs(SearchViewSnapshot snapshot, SearchViewProjectionKind projection) => projection switch
    {
        SearchViewProjectionKind.Files => snapshot.Files.Keys,
        SearchViewProjectionKind.GenericDirectories or SearchViewProjectionKind.AlbumDirectories => snapshot.Directories.Keys,
        SearchViewProjectionKind.TrackGroups => snapshot.Tracks.Keys,
        SearchViewProjectionKind.AlbumGroups => snapshot.Albums.Keys,
        _ => throw new ArgumentException("Unknown Search View projection.", nameof(projection)),
    };

    /// <summary>
    /// What a revision's listed items add up to: the view's counters and the
    /// selection of every item. Publication moves each changed item from its old
    /// to its new contribution, then seals the result with the revision.
    /// </summary>
    internal sealed class SearchViewTotals
    {
        private long items, selectedPublic, selectedLocked, selectable;
        private FileTally files;
        private readonly long[] misses = new long[SearchPreferenceMisses.ConditionCount];

        public SearchViewSelectionCounts Selection => new(selectedPublic, selectedLocked, items);

        public SearchViewTotals Copy()
        {
            var copy = new SearchViewTotals { items = items, selectedPublic = selectedPublic, selectedLocked = selectedLocked,
                selectable = selectable, files = files };
            misses.CopyTo(copy.misses, 0);
            return copy;
        }

        public SearchViewCounters Counters(SearchSourceCounters source, int observedPeers) => new(
            source.PublicFileCount, source.LockedFileCount, source.PublicBytes, source.LockedBytes, observedPeers,
            ProjectedFileCount: files.Public + files.Locked,
            ProjectedPublicFileCount: files.Public,
            ProjectedLockedFileCount: files.Locked,
            PreferredFileCount: files.Preferred,
            OtherFileCount: files.Public + files.Locked - files.Preferred,
            TopLevelItemCount: items,
            SelectableOptionCount: selectable,
            OtherMisses: new((long[])misses.Clone()));

        public void Move(SearchViewSnapshot before, SearchViewSnapshot next, SearchViewProjectionKind kind, string key)
        {
            Add(ItemContribution.Of(before, kind, key), -1);
            Add(ItemContribution.Of(next, kind, key), 1);
        }

        public void MoveFolderFiles(SearchViewSnapshot before, SearchViewSnapshot next, string key)
        {
            if (before.Directories.TryGetValue(key, out var old)) files -= FileTally.Matching(old);
            if (next.Directories.TryGetValue(key, out var current)) files += FileTally.Matching(current);
        }

        private void Add(ItemContribution? contribution, long sign)
        {
            if (contribution is not { } item) return;
            items += sign;
            selectedPublic += sign * item.Selection.PublicFileCount;
            selectedLocked += sign * item.Selection.LockedFileCount;
            selectable += sign * item.Selectable;
            files = sign > 0 ? files + item.Files : files - item.Files;
            // Each listed Other result counts once per configured condition it misses.
            if (item.TierFile is { PreferenceTier: SearchPreferenceTier.Other } file)
                foreach (SearchPreferenceCondition condition in file.ConfiguredPreferredConditions)
                    if (!file.SatisfiedPreferredConditions.Contains(condition)) misses[(int)condition] += sign;
        }
    }

    /// <summary>
    /// What one listed item adds to its revision: the selection of the item, the
    /// files it lists, its selectable options and, where results are listed in
    /// preference tiers, the file that places it.
    /// </summary>
    internal readonly record struct ItemContribution(
        SearchViewSelectionCounts Selection, FileTally Files, long Selectable, SearchViewFile? TierFile)
    {
        public static ItemContribution? Of(SearchViewSnapshot snapshot, SearchViewProjectionKind kind, string key)
        {
            switch (kind)
            {
                case SearchViewProjectionKind.Files when snapshot.Files.TryGetValue(key, out var row):
                    var file = FileTally.Of(row.Value);
                    return new(Selected(row.Value), file, file.Public, row.Value);
                case SearchViewProjectionKind.TrackGroups when snapshot.Tracks.TryGetValue(key, out var track):
                    return new(Selected(track.Value.Representative), track.OptionFiles, track.Value.SelectableOptionCount, null);
                case SearchViewProjectionKind.AlbumGroups when snapshot.Albums.TryGetValue(key, out var album):
                    // Option folders' files move per folder; see SearchViewTotals.MoveFolderFiles.
                    return new(Selected(snapshot.Directories[album.Representative]), default, album.SelectableOptionCount, null);
                case SearchViewProjectionKind.GenericDirectories or SearchViewProjectionKind.AlbumDirectories
                    when snapshot.Directories.TryGetValue(key, out var directory):
                    var matching = FileTally.Matching(directory);
                    // Album searches list folders in tiers by their best file.
                    return new(Selected(directory), matching, matching.Public,
                        kind == SearchViewProjectionKind.AlbumDirectories ? directory.Value.BestChild : null);
                default:
                    return null;
            }
        }

        private static SearchViewSelectionCounts Selected(SearchViewFile file)
            => file.Input.Visibility == SearchResultVisibility.Public ? new(1, 0, 1) : new(0, 1, 1);
        private static SearchViewSelectionCounts Selected(DirectoryRow directory) => new(directory.PublicCount, directory.LockedCount, 1);
    }

    public SearchViewSelectionCounts CountTopLevelSelection(RefSelectionMode mode, IReadOnlySet<string> refs, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateSelectionMode(mode);
        var projectionKind = View.ProjectionKind;
        var counts = mode == RefSelectionMode.Only ? new SearchViewSelectionCounts(0, 0) : Totals.Selection;
        foreach (string key in refs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = ItemContribution.Of(this, projectionKind, key)?.Selection ?? new(0, 0, 0);
            int sign = mode == RefSelectionMode.Only ? 1 : -1;
            counts = new(counts.PublicFileCount + sign * item.PublicFileCount,
                counts.LockedFileCount + sign * item.LockedFileCount, counts.SelectedItemCount + sign * item.SelectedItemCount);
        }
        return counts;
    }

    internal static void ValidateSelectionMode(RefSelectionMode mode)
    {
        if (mode is not (RefSelectionMode.Only or RefSelectionMode.AllExcept)) throw new ArgumentException("Selection mode must be Only or AllExcept.", nameof(mode));
    }

    internal static IEnumerable<string> DirectoryParents(SearchViewSnapshot snapshot, string fileRef)
        => (snapshot.Parents.GetValueOrDefault(fileRef) ?? []).Where(snapshot.Directories.ContainsKey);
    internal static IEnumerable<string> AlbumParents(SearchViewSnapshot snapshot, string directoryRef)
        => (snapshot.Parents.GetValueOrDefault(directoryRef) ?? [])
            .Where(key => snapshot.Albums.TryGetValue(key, out var album) && album.Options.Contains(directoryRef));

    public IReadOnlyList<SearchViewFileRefInfo> ReadDirectoryFileRefs(IReadOnlyCollection<string> refs, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var rows = new List<SearchViewFileRefInfo>();
        foreach (string key in refs.Distinct(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Files.TryGetValue(key, out var file))
                foreach (string directory in DirectoryParents(this, key))
                    rows.Add(new(key, directory, file.Value.Input.Visibility));
        }
        return rows;
    }

    public SearchViewSelectionCounts CountObservedDirectoryFiles(string directoryRef, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Directories.TryGetValue(directoryRef, out var directory)
            ? new SearchViewSelectionCounts(directory.PublicCount, directory.LockedCount)
            : new(0, 0);
    }

    public IEnumerable<SearchViewCommitItem> ReadCommitItems(RefSelectionMode mode, IReadOnlySet<string> refs,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateSelectionMode(mode);
        var projectionKind = View.ProjectionKind;
        // Resolve containers first so acceptance can suppress separately selected
        // children. Ordinary explicit choices look up only the requested identities.
        foreach (string key in (mode == RefSelectionMode.Only ? refs : TopRefs(this, projectionKind)).Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (mode == RefSelectionMode.AllExcept && refs.Contains(key)) continue;
            if (TopItem(this, projectionKind, key) is { } item) yield return item;
        }
        if (mode != RefSelectionMode.Only || projectionKind == SearchViewProjectionKind.Files) yield break;
        if (projectionKind == SearchViewProjectionKind.AlbumGroups)
            foreach (string key in refs.Order(StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Directories.TryGetValue(key, out var directory)) continue;
                var parents = AlbumParents(this, key).Order(StringComparer.Ordinal).ToArray();
                if (parents.Length > 0)
                    yield return new(key, null, directory.Value, ContainerRefs: parents);
            }
        foreach (string key in refs.Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Files.TryGetValue(key, out var file)) continue;
            if (projectionKind is SearchViewProjectionKind.GenericDirectories or SearchViewProjectionKind.AlbumDirectories)
            {
                string? parent = DirectoryParents(this, key).Order(StringComparer.Ordinal).FirstOrDefault();
                if (parent != null) yield return new(key, file.Value, null, ParentRef: parent);
            }
            else if (projectionKind == SearchViewProjectionKind.TrackGroups)
            {
                var parents = (Parents.GetValueOrDefault(key) ?? []).Where(Tracks.ContainsKey)
                    .Order(StringComparer.Ordinal).ToArray();
                if (parents.Length > 0) yield return new(key, file.Value, null, ContainerRefs: parents);
            }
            else
            {
                var containers = new HashSet<string>(StringComparer.Ordinal);
                foreach (string directory in DirectoryParents(this, key))
                    foreach (string parent in AlbumParents(this, directory))
                    {
                        containers.Add(directory);
                        containers.Add(parent);
                    }
                if (containers.Count > 0)
                    yield return new(key, file.Value, null, ContainerRefs: containers.Order(StringComparer.Ordinal).ToArray());
            }
        }
    }

    public IEnumerable<SearchViewFile> ReadPublicTrackGroupOptions(string groupRef, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Tracks.TryGetValue(groupRef, out var group)) yield break;
        foreach (var position in group.Options)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = Files[position.Ref].Value;
            if (file.Input.Visibility == SearchResultVisibility.Public) yield return file;
        }
    }
    public IEnumerable<SearchViewDirectory> ReadPublicAlbumGroupOptions(string groupRef, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Albums.TryGetValue(groupRef, out var group)) yield break;
        foreach (string option in group.Options)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = Directories[option];
            if (directory.Value.PublicMatchingFileCount > 0) yield return directory.Value;
        }
    }
    public IEnumerable<SearchViewDirectoryFile> ReadPublicDirectoryFiles(string directoryRef, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = StartActivity("directory-files", View.Id, Revision.Revision);
        if (!Directories.TryGetValue(directoryRef, out var directory)) yield break;
        foreach (var position in directory.Children)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = DirectoryFile(this, position);
            if (file.File.Input.Visibility == SearchResultVisibility.Public) yield return file;
        }
    }
    public IEnumerable<SearchViewDirectoryFileMembership> ReadDirectoryFileMemberships(string directoryRef, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Directories.TryGetValue(directoryRef, out var directory)) yield break;
        foreach (var position in directory.Children)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new(position.Ref, position.RelativePath, Files[position.Ref].Value.Input.Visibility);
        }
    }
}

/// <summary>A set of listed files by visibility and preference tier.</summary>
internal readonly record struct FileTally(long Public, long Locked, long Preferred)
{
    public static FileTally Of(SearchViewFile file) => new(
        file.Input.Visibility == SearchResultVisibility.Locked ? 0 : 1,
        file.Input.Visibility == SearchResultVisibility.Locked ? 1 : 0,
        file.PreferenceTier == SearchPreferenceTier.Preferred ? 1 : 0);
    public static FileTally Matching(SearchViewCache.DirectoryRow directory) => new(directory.Value.PublicMatchingFileCount,
        directory.Value.LockedMatchingFileCount, directory.Value.PreferredMatchingFileCount);
    public static FileTally operator +(FileTally a, FileTally b) => new(a.Public + b.Public, a.Locked + b.Locked, a.Preferred + b.Preferred);
    public static FileTally operator -(FileTally a, FileTally b) => new(a.Public - b.Public, a.Locked - b.Locked, a.Preferred - b.Preferred);
}
