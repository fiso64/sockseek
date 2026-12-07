using Sockseek.Core.Models;
using Sockseek.Core.Snapshots;
using Soulseek;

namespace Sockseek.Core.PeerBrowsing;

/// <summary>
/// One-shot fallback for directory retrieval outside the daemon. It consumes the
/// same browse transport but retains only the requested public subtree. Daemon
/// execution supplies <c>PeerBrowseService</c> instead so acquisitions can be
/// reused and paged from an artifact.
/// </summary>
public sealed class OneShotPeerDirectorySource(IPeerBrowseTransport transport)
    : IPeerDirectorySource
{
    private readonly IPeerBrowseTransport transport = transport
        ?? throw new ArgumentNullException(nameof(transport));

    public async Task<PeerDirectorySnapshot> RetrieveDirectoryAsync(
        PeerDirectoryIdentity directory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(directory);
        directory.RequireAdvertisedFolder();
        var sink = new RequestedDirectorySink(directory);
        // A directory-content reply cannot establish complete subtree membership;
        // see IPeerDirectorySource for the full-browse compatibility requirement.
        await transport.ReceiveAsync(
            directory.Username,
            sink,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return sink.Snapshot;
    }

    private sealed class RequestedDirectorySink(PeerDirectoryIdentity identity)
        : IPeerBrowseRowSink
    {
        private readonly string requestedIdentity =
            PeerBrowsePath.NormalizeDirectoryIdentity(identity.FolderPath);
        private readonly List<PeerFileTarget> targets = [];
        private readonly HashSet<string> directories = new(StringComparer.Ordinal);
        private readonly HashSet<string> files = new(StringComparer.Ordinal);
        private string? currentDirectoryIdentity;
        private string? currentDirectoryWirePath;
        private PeerBrowseWireFile? currentFile;
        private PeerBrowseFilePath currentFilePath;
        private string? currentExtension;
        private List<FileAttributeSnapshot>? currentAttributes;
        private PeerBrowseFileMetadata metadata;
        private bool collectingDirectory, collectingFile;
        private bool completed;

        public PeerDirectorySnapshot Snapshot
            => completed
                ? new PeerDirectorySnapshot(identity, targets, isComplete: true)
                : throw new InvalidOperationException("The directory browse is not complete.");

        public ValueTask BeginDirectoryAsync(
            string wirePath,
            PeerShareVisibility visibility,
            int fileCount,
            CancellationToken cancellationToken = default)
        {
            EnsureNoOpenFile();
            // As in a daemon browse, a folder or file the peer listed wrongly is left
            // out, and one listed twice keeps its first listing.
            bool valid = PeerBrowsePath.TryNormalizeDirectoryIdentity(wirePath, out string? directoryIdentity)
                         && directories.Add(directoryIdentity!);
            collectingDirectory = valid
                                  && visibility == PeerShareVisibility.Public
                                  && PeerBrowsePath.IsSameOrDescendant(directoryIdentity!, requestedIdentity);
            currentDirectoryIdentity = directoryIdentity;
            currentDirectoryWirePath = wirePath;
            return ValueTask.CompletedTask;
        }

        public ValueTask BeginFileAsync(
            PeerBrowseWireFile file,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(file);
            EnsureNoOpenFile();
            collectingFile = false;
            if (!collectingDirectory)
                return ValueTask.CompletedTask;
            if (currentDirectoryIdentity is null || currentDirectoryWirePath is null)
                throw Invalid("a file appeared before its directory");
            if (file.AttributeCount < 0)
                throw Invalid("a file attribute count was negative");
            if (!PeerBrowsePath.TryResolveFile(
                    currentDirectoryIdentity,
                    currentDirectoryWirePath,
                    file.Filename,
                    out currentFilePath)
                || !files.Add(currentFilePath.IdentityFilename))
                return ValueTask.CompletedTask;

            collectingFile = true;
            currentFile = file;
            currentExtension = PeerBrowsePath.FileExtension(file.Extension);
            currentAttributes = file.AttributeCount == 0 ? null : [];
            metadata = default;
            return ValueTask.CompletedTask;
        }

        public ValueTask AddAttributeAsync(
            PeerBrowseWireAttribute attribute,
            CancellationToken cancellationToken = default)
        {
            if (!collectingFile)
                return ValueTask.CompletedTask;
            if (currentFile is null || currentAttributes is null)
                throw Invalid("a file attribute appeared outside its declared file");
            if (currentAttributes.Count >= currentFile.AttributeCount)
                throw Invalid("a file contained more attributes than declared");

            currentAttributes.Add(new FileAttributeSnapshot(
                ((FileAttributeType)attribute.Type).ToString(),
                attribute.Value,
                attribute.Type));
            metadata = metadata.WithAttribute(attribute.Type, attribute.Value);
            return ValueTask.CompletedTask;
        }

        public ValueTask EndFileAsync(CancellationToken cancellationToken = default)
        {
            if (!collectingFile)
                return ValueTask.CompletedTask;
            if (currentFile is null)
                throw Invalid("a file ended before it began");
            if ((currentAttributes?.Count ?? 0) != currentFile.AttributeCount)
                throw Invalid("a file contained fewer attributes than declared");

            targets.Add(new PeerFileTarget(
                new PeerFileIdentity(identity.Username, currentFilePath.WireFilename),
                Math.Max(0, currentFile.Size),
                currentExtension,
                metadata.BitRate,
                metadata.BitDepth,
                metadata.SampleRate,
                metadata.Length,
                currentAttributes));
            collectingFile = false;
            currentFile = null;
            currentExtension = null;
            currentAttributes = null;
            return ValueTask.CompletedTask;
        }

        public ValueTask CompleteAsync(CancellationToken cancellationToken = default)
        {
            EnsureNoOpenFile();
            completed = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private void EnsureNoOpenFile()
        {
            if (currentFile is not null)
                throw Invalid("the response changed rows before the current file ended");
        }

        private static PeerBrowseProtocolException Invalid(string detail)
            => new($"The peer returned an invalid browse response: {detail}.");
    }
}
