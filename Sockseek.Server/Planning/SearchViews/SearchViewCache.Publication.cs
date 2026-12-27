using Sockseek.Api;
using System.Collections.Immutable;
using Sockseek.Core.Models;
using Sockseek.Core.Services;

namespace Sockseek.Server.Planning;

public sealed partial class SearchViewCache
{
    public SearchViewDirectoryPublishResult PublishRetrievedDirectory(Guid viewId, string directoryRef,
        PeerDirectorySnapshot snapshot, IReadOnlyList<ProjectedFileCandidate> files, SearchProjectionInput peerObservation,
        CancellationToken cancellationToken = default, Guid? existingObservationId = null)
    {
        if (!StringComparer.Ordinal.Equals(peerObservation.Username, snapshot.Identity.Username))
            throw new ArgumentException("The peer observation does not match the retrieved directory peer.", nameof(peerObservation));
        var sizes = snapshot.Files.ToImmutableDictionary(file => file.Filename, file => file.Size, StringComparer.Ordinal);
        if (files.Any(file => file.Input.Visibility != SearchResultVisibility.Public
            || file.Input.Username != snapshot.Identity.Username || !sizes.ContainsKey(file.Input.Filename)))
            throw new ArgumentException("Projected directory files must belong to the retrieved snapshot.", nameof(files));
        var view = RequireView(viewId);
        lock (view.Gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var now = clock.GetUtcNow();
            if (view.ExpiresAt(now) <= now)
                throw new KeyNotFoundException("The Search View expired; refresh it before selecting results.");
            var current = view.Current(now);
            var before = view.Revisions[current.Revision];
            var known = before.Directories.GetValueOrDefault(directoryRef) ?? before.HiddenDirectories.GetValueOrDefault(directoryRef)
                ?? throw new KeyNotFoundException("The search-view directory was not found.");
            var identity = new PeerDirectoryIdentity(known.Value.Username, known.Value.FolderPath);
            if (identity != snapshot.Identity)
                throw new InvalidOperationException("The retrieved directory identity does not match the search-view ref.");
            before.Directories.TryGetValue(directoryRef, out var directory);
            SearchDirectoryObservation observation;
            if (existingObservationId is { } retainedId)
            {
                if (directory?.ObservationId == retainedId) return new SearchViewDirectoryPublishResult(current, 0);
                // A newer retrieval replaced this one, or the search was deleted.
                if (GetDirectoryObservation(current.SourceJobId, identity) is not { } retained || retained.Id != retainedId)
                    return new SearchViewDirectoryPublishResult(current, 0);
                observation = retained;
            }
            else
            {
                observation = new(Guid.NewGuid(), directoryRef, current.SourceRevision, snapshot, peerObservation);
                observations.GetOrAdd(current.SourceJobId, _ => new())[identity] = observation;
            }
            // An arriving root can absorb a directory while its browse is in flight.
            // Reuse its observation in refinements without restoring removed membership.
            if (directory == null) return new SearchViewDirectoryPublishResult(current, 0);
            var summary = current with { Revision = checked(current.Revision + 1) };
            var next = Copy(before, summary);
            var changed = new HashSet<string>(StringComparer.Ordinal);
            if (summary.ProjectionKind == SearchViewProjectionKind.GenericDirectories && !string.IsNullOrWhiteSpace(summary.Definition.Projection.FilterText))
            {
                var matches = summary.Definition.Projection.CreateFileFilter();
                var visible = new List<ProjectedFileCandidate>();
                var hidden = new List<SearchProjectionInput>();
                foreach (var file in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (matches(file.Input)) visible.Add(file);
                    else hidden.Add(file.Input);
                }
                if (hidden.Count > 0) next.AddFilteredFiles(hidden, cancellationToken);
                files = visible;
            }
            AddFiles(next, summary, files, changed, cancellationToken);
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                directory = AddChild(next, directory, RequireFile(next, summary, file.Input).Value);
            }
            long bytes = 0, unknown = 0;
            foreach (var child in directory.Children)
            {
                var input = next.Files[child.Ref].Value.Input;
                long? size = ObservedSize(input, sizes);
                if (size.HasValue) bytes = checked(bytes + size.Value); else unknown++;
            }
            directory = directory with { ObservationId = observation.Id, RetrievedSizes = sizes, KnownBytes = bytes, UnknownSizes = unknown,
                Value = directory.Value with { IsFullyRetrieved = snapshot.IsComplete, AudioFileCount = directory.AudioCount,
                    RetrievedFileCount = directory.PublicCount + directory.LockedCount, RetrievedBytes = unknown == 0 ? bytes : null } };
            next.Directories = next.Directories.SetItem(directoryRef, directory);
            summary = FinishPublication(view, before, next, summary, current.Counters.Source,
                changed, new HashSet<string> { directoryRef }, new HashSet<string>(), []);
            return new SearchViewDirectoryPublishResult(summary, changed.Count);
        }
    }

    public SearchDirectoryObservation? GetDirectoryObservation(Guid sourceJobId, PeerDirectoryIdentity identity)
        => observations.GetValueOrDefault(sourceJobId)?.GetValueOrDefault(identity);

    /// <summary>The folders retrieved from a search's results.</summary>
    public IReadOnlyList<SearchDirectoryObservation> GetDirectoryObservations(Guid sourceJobId)
        => observations.TryGetValue(sourceJobId, out var directories) ? [.. directories.Values] : [];

    /// <summary>The searches with retrieved folders.</summary>
    internal ICollection<Guid> SearchesWithRetrievedFolders => observations.Keys;

    /// <summary>Drops the folders retrieved from a search that was deleted.</summary>
    public void ForgetDirectoryObservations(Guid sourceJobId) => observations.TryRemove(sourceJobId, out _);

    /// <summary>The retrieved folders a view shows without what was retrieved.</summary>
    public IEnumerable<SearchDirectoryObservation> ReadUnappliedDirectoryObservations(Guid viewId,
        CancellationToken cancellationToken = default)
    {
        if (Get(viewId, cancellationToken) is not { } view
            || GetDirectoryObservations(view.SourceJobId) is not { Count: > 0 } retrieved
            || GetSnapshot(viewId, view.Revision, cancellationToken) is not { } snapshot) yield break;
        foreach (var observation in retrieved)
            if (snapshot.Directories.TryGetValue(observation.DirectoryRef, out var directory)
                && directory.ObservationId != observation.Id)
                yield return observation;
    }
}
