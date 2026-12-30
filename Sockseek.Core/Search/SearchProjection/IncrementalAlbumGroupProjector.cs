using Sockseek.Api;
using Sockseek.Core.Jobs;
using Sockseek.Core.Models;
using Sockseek.Core.Settings;

namespace Sockseek.Core.Services;

/// <param name="StableIdentity">The folder that founded the group, which no other group shares.</param>
public sealed record SearchViewProjectedAlbumGroup(
    PeerDirectoryIdentity StableIdentity,
    AlbumQuery Query,
    int ShareCount,
    long SelectableOptionCount,
    AlbumFolder Representative,
    IReadOnlyList<AlbumFolder> Options);

/// <param name="Groups">Founders of the groups whose folders changed, including groups that are gone.</param>
/// <param name="MovedFolders">Folders that were taken out of a group, wherever they are now.</param>
internal sealed record AlbumGroupChanges(HashSet<PeerPathKey> Groups, HashSet<PeerPathKey> MovedFolders);

/// <summary>
/// Groups folders that hold the same album. Folders are taken by username and
/// path: each joins the first group whose founder it matches, or else founds one.
/// The groups depend only on the folders, not on the order they arrive in, and
/// an arrival reconsiders only the folders it can move.
/// </summary>
public sealed class IncrementalAlbumGroupProjector
{
    private readonly AlbumQuery query;
    private readonly SearchSettings search;
    private readonly int maxDiff;
    private readonly Dictionary<PeerPathKey, Member> members = [];
    private readonly Dictionary<PeerPathKey, Group> groups = [];
    private readonly Dictionary<(int TrackCount, int LengthBand), List<Group>> groupsByLength = [];
    private readonly SortedSet<PeerPathKey> unplaced = new(PeerPathKey.Order);

    public IncrementalAlbumGroupProjector(AlbumQuery query, SearchSettings search)
    {
        this.query = query;
        this.search = search;
        maxDiff = search.GroupLengthTol;
    }

    public void AddRange(IEnumerable<AlbumFolder> albums)
    {
        foreach (AlbumFolder folder in albums)
        {
            var member = new Member(folder);
            if (members.TryAdd(member.Key, member)) unplaced.Add(member.Key);
        }
        PlaceFolders(new([], []));
    }

    internal AlbumGroupChanges ApplyChanges(AlbumFolderProjectionChanges folders)
    {
        var changes = new AlbumGroupChanges([], []);
        foreach (AlbumFolder folder in folders.Removed)
            if (members.Remove(new(folder.Username, folder.FolderPath), out Member? removed))
            {
                Detach(removed, changes);
                unplaced.Remove(removed.Key);
            }
        foreach (AlbumFolder folder in folders.Added.Concat(folders.Updated))
        {
            var member = new Member(folder);
            if (members.TryGetValue(member.Key, out Member? previous))
            {
                if (previous.Group is { } group && previous.IsGroupedLike(member))
                {
                    group.Remove(previous);
                    previous.Folder = folder;
                    group.Add(previous);
                    changes.Groups.Add(group.Key);
                    continue;
                }
                Detach(previous, changes);
            }
            members[member.Key] = member;
            unplaced.Add(member.Key);
        }
        PlaceFolders(changes);
        return changes;
    }

    public List<AlbumJob> Snapshot()
        => SharedGroups()
            .Select(group => SearchResultProjector.CreateAlbumGroupJob(query, group.Versions.ToList()))
            .ToList();

    public List<SearchViewProjectedAlbumGroup> SnapshotForSearchView()
        => SharedGroups().Select(ProjectGroup).ToList();

    internal SearchViewProjectedAlbumGroup? SnapshotGroupForSearchView(PeerPathKey founder)
        => groups.TryGetValue(founder, out Group? group) && group.UserCount >= search.EffectiveMinGroupShares
            ? ProjectGroup(group)
            : null;

    internal (AlbumFolder Folder, PeerPathKey Group)? FindFolderForSearchView(PeerPathKey key)
        => members.TryGetValue(key, out Member? member) && member.Group is { } group
            ? (member.Folder, group.Key)
            : null;

    private IEnumerable<Group> SharedGroups()
        => groups.Values
            .Where(group => group.UserCount >= search.EffectiveMinGroupShares)
            .OrderByDescending(group => group.UserCount)
            .ThenBy(group => group.Key, PeerPathKey.Order);

    private SearchViewProjectedAlbumGroup ProjectGroup(Group group)
    {
        IReadOnlyList<AlbumFolder> options = group.Versions.ToArray();
        AlbumFolder representative = options[0];
        AlbumQuery groupQuery = string.IsNullOrWhiteSpace(representative.FolderPath)
            ? new AlbumQuery(query)
            : new AlbumQuery(query) { Album = Utils.GetBaseNameSlsk(representative.FolderPath) };
        return new SearchViewProjectedAlbumGroup(
            group.Founder.Folder.DirectoryIdentity,
            groupQuery,
            group.UserCount,
            group.SelectableOptionCount,
            representative,
            options);
    }

    // Placing a folder can only move folders that come after it, so taking the
    // unplaced ones in order places each of them once.
    private void PlaceFolders(AlbumGroupChanges changes)
    {
        while (unplaced.Count > 0)
        {
            PeerPathKey key = unplaced.Min;
            unplaced.Remove(key);
            Member member = members[key];
            // Without audio there is nothing to compare.
            if (member.Lengths.IsEmpty) continue;

            Group? match = null;
            foreach (Group group in GroupsNear(member, bands: 1))
                if (PeerPathKey.Order.Compare(group.Key, match?.Key ?? key) < 0 && Matches(group.Founder, member))
                    match = group;
            if (match == null)
            {
                // Later folders that match the new founder leave the later group they were in.
                // Those are within the tolerance of their own founder, so up to two bands away.
                foreach (Group later in GroupsNear(member, bands: 2).Where(group => PeerPathKey.Order.Compare(group.Key, key) > 0).ToArray())
                    foreach (Member other in later.Members.Where(other => Matches(member, other)).ToArray())
                        Detach(other, changes);
                match = new Group(member);
                groups.Add(key, match);
                if (!groupsByLength.TryGetValue(LengthKey(member), out var sameLength))
                    groupsByLength.Add(LengthKey(member), sameLength = []);
                sameLength.Add(match);
            }
            match.Add(member);
            changes.Groups.Add(match.Key);
        }
    }

    // A group ends with its founder: the folders left in it are placed again.
    private void Detach(Member member, AlbumGroupChanges changes)
    {
        if (member.Group is not { } group) return;
        changes.Groups.Add(group.Key);
        Member[] leaving = [member];
        if (ReferenceEquals(group.Founder, member))
        {
            leaving = group.Members.ToArray();
            groups.Remove(group.Key);
            List<Group> sameLength = groupsByLength[LengthKey(member)];
            sameLength.Remove(group);
            if (sameLength.Count == 0) groupsByLength.Remove(LengthKey(member));
        }
        foreach (Member other in leaving)
        {
            group.Remove(other);
            changes.MovedFolders.Add(other.Key);
            // Unless the folder itself is gone or replaced.
            if (members.TryGetValue(other.Key, out Member? current) && ReferenceEquals(current, other))
                unplaced.Add(other.Key);
        }
    }

    // Folders within the tolerance of each other start in the same or a neighbouring band.
    private IEnumerable<Group> GroupsNear(Member member, int bands)
    {
        var (trackCount, band) = LengthKey(member);
        for (int offset = -bands; offset <= bands; offset++)
            if (groupsByLength.TryGetValue((trackCount, band + offset), out var near))
                foreach (Group group in near)
                    yield return group;
    }

    private (int TrackCount, int LengthBand) LengthKey(Member member)
        => (member.Lengths.Length, (int)Math.Floor(member.Lengths.Span[0] / (double)Math.Max(1L, (long)maxDiff + 1)));

    private bool Matches(Member founder, Member member)
    {
        ReadOnlySpan<int> a = founder.Lengths.Span, b = member.Lengths.Span;
        // Single tracks and uniform-length previews have no distinctive
        // running order. Require corroborating artist/title information.
        return Searcher.AlbumLengthsAreSimilar(a, b, maxDiff)
            && (a[0] != a[^1] && b[0] != b[^1] || RepresentativeTracksMatch(founder.TrackQuery, member.TrackQuery));
    }

    private static bool RepresentativeTracksMatch(SongQuery? a, SongQuery? b)
        => a == null || b == null
            || (b.Artist.ContainsIgnoreCase(a.Artist) || a.Artist.ContainsIgnoreCase(b.Artist))
                && (b.Title.ContainsIgnoreCase(a.Title) || a.Title.ContainsIgnoreCase(b.Title));

    /// <summary>A folder, with the facts its group is decided by.</summary>
    private sealed class Member(AlbumFolder folder)
    {
        private readonly string? representativeFilename = folder.HasSearchMetadata
            ? folder.SearchRepresentativeAudioFilename
            : folder.Files.FirstOrDefault(file => !file.IsNotAudio)?.Filename;
        private SongQuery? trackQuery;

        public PeerPathKey Key { get; } = new(folder.Username, folder.FolderPath);
        public AlbumFolder Folder { get; set; } = folder;
        public Group? Group { get; set; }
        public ReadOnlyMemory<int> Lengths { get; } = folder.HasSearchMetadata
            ? folder.SortedAudioLengths
            : folder.Files
                .Where(file => !file.IsNotAudio)
                .Select(file => file.Candidate.Length ?? -1)
                .Order()
                .ToArray();
        public SongQuery? TrackQuery => representativeFilename == null ? null
            : trackQuery ??= Searcher.InferSongQuery(representativeFilename, new SongQuery());

        public bool IsGroupedLike(Member other)
            => representativeFilename == other.representativeFilename && Lengths.Span.SequenceEqual(other.Lengths.Span);
    }

    private sealed class Group(Member founder)
    {
        private static readonly Comparer<Member> RelevanceOrder =
            Comparer<Member>.Create((x, y) => SearchRelevanceOrder.CompareFolders(x.Folder, y.Folder));

        private readonly List<Member> members = [];
        private readonly Dictionary<string, int> userCounts = new(StringComparer.Ordinal);
        private long? selectableOptionCount;

        public Member Founder => founder;
        public PeerPathKey Key => founder.Key;
        public IReadOnlyList<Member> Members => members;
        public IEnumerable<AlbumFolder> Versions => members.Select(member => member.Folder);
        public int UserCount => userCounts.Count;
        // Automatic execution can keep candidate files lazy. Count only when a
        // result view asks, then maintain the count alongside membership.
        public long SelectableOptionCount => selectableOptionCount ??= Versions.LongCount(HasPublicFile);

        public void Add(Member member)
        {
            int index = members.BinarySearch(member, RelevanceOrder);
            members.Insert(index < 0 ? ~index : index, member);
            member.Group = this;
            if (selectableOptionCount != null && HasPublicFile(member.Folder)) selectableOptionCount++;
            userCounts[member.Key.Username] = userCounts.GetValueOrDefault(member.Key.Username) + 1;
        }

        public void Remove(Member member)
        {
            int index = members.BinarySearch(member, RelevanceOrder);
            if (index < 0) throw new InvalidDataException("An album folder is missing from its group.");
            members.RemoveAt(index);
            member.Group = null;
            if (selectableOptionCount != null && HasPublicFile(member.Folder)) selectableOptionCount--;
            if (--userCounts[member.Key.Username] == 0) userCounts.Remove(member.Key.Username);
        }

        private static bool HasPublicFile(AlbumFolder folder)
            => folder.ProjectionFiles is { } projected
                ? projected.Any(file => file.Input.Visibility != SearchResultVisibility.Locked)
                // Explicitly constructed/browsed folders already own candidate files.
                : folder.Files.Any(file => file.Candidate.Visibility != SearchResultVisibility.Locked);
    }
}
