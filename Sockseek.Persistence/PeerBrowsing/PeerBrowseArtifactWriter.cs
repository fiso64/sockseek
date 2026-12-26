using System.Buffers;
using System.Buffers.Binary;
using Sockseek.Core.Models;
using Sockseek.Core.PeerBrowsing;

namespace Sockseek.Persistence.PeerBrowsing;

/// <summary>Validates one browse generation as it streams in and durably publishes its immutable facts.</summary>
public sealed class PeerBrowseArtifactWriter : IPeerBrowseRowSink
{
    // Every ancestor is kept with its full path, so depth multiplies what a listing
    // costs. Real folders are rarely more than a dozen deep.
    private const int MaxDirectoryDepth = 256;

    private readonly PeerBrowseArtifactStore store;
    private readonly PeerBrowseResource resource;
    private readonly string stagingPath;
    private readonly PeerBrowseArtifactBuilder builder;
    private readonly Dictionary<string, int> directoryIds = new(StringComparer.Ordinal);
    private readonly ArrayBufferWriter<byte> attributes = new();
    private string? directoryIdentity;
    private string? directoryWirePath;
    private int directoryId;
    private PeerShareVisibility visibility;
    private PeerBrowseWireFile? file;
    private long fileCount;
    private PeerBrowseFilePath filePath;
    private string? extension;
    private int attributeCount;
    private long directoryCount, totalBytes;
    // The current directory or file is left out; its rows are still read through.
    private bool skippingDirectory, invalidName;
    private long skippedDirectories, skippedFiles, duplicateFiles, invalidFileNames;
    private bool completed, disposed;

    private PeerBrowseArtifactWriter(PeerBrowseArtifactStore store, PeerBrowseResource resource)
    {
        this.store = store;
        this.resource = resource;
        stagingPath = store.GetStagingPath(resource.BrowseId);
        builder = new PeerBrowseArtifactBuilder(stagingPath);
    }

    internal static ValueTask<PeerBrowseArtifactWriter> CreateAsync(
        PeerBrowseArtifactStore store, PeerBrowseResource resource, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new PeerBrowseArtifactWriter(store, resource));
    }

    public PeerBrowseEntryIssues Issues => new(skippedDirectories, skippedFiles, duplicateFiles, invalidFileNames);

    public ValueTask BeginDirectoryAsync(string wirePath, PeerShareVisibility visibility, int fileCount,
        CancellationToken cancellationToken = default)
    {
        EnsureWritable(cancellationToken);
        if (file is not null)
            throw Invalid("a new directory began before the previous file ended");
        if (fileCount < 0)
            throw Invalid("directory file count cannot be negative");
        var directories = builder.Directories;
        // A folder listed twice keeps its first listing. Files only in the second are lost.
        skippingDirectory = !PeerBrowsePath.TryNormalizeDirectoryIdentity(wirePath, out string? identity)
            || identity.AsSpan().Count('\\') >= MaxDirectoryDepth
            || directoryIds.TryGetValue(identity, out int listed) && !directories[listed - 1].Synthetic;
        if (skippingDirectory)
        {
            skippedDirectories++;
            directoryIdentity = directoryWirePath = null;
            return ValueTask.CompletedTask;
        }
        string[] components = identity!.Split('\\');
        int parent = 0;
        string prefix = "";
        for (int index = 0; index < components.Length; index++)
        {
            bool synthetic = index != components.Length - 1;
            // The folder's own path is usually the string already kept as its wire path.
            prefix = !synthetic ? identity : index == 0 ? components[index] : prefix + "\\" + components[index];
            if (directoryIds.TryGetValue(prefix, out int id))
            {
                var existing = directories[id - 1];
                if (!synthetic || existing.Synthetic)
                    directories[id - 1] = existing with
                    {
                        WirePath = synthetic ? prefix : wirePath,
                        Visibility = synthetic && existing.Visibility != (PeerBrowseEntryVisibility)visibility
                            ? PeerBrowseEntryVisibility.Mixed : (PeerBrowseEntryVisibility)visibility,
                        Synthetic = synthetic,
                    };
                parent = id;
            }
            else
            {
                directories.Add(new(parent, synthetic ? prefix : wirePath, (PeerBrowseEntryVisibility)visibility, synthetic));
                parent = directories.Count;
                directoryIds.Add(prefix, parent);
            }
        }
        directoryId = parent;
        directoryIdentity = identity;
        directoryWirePath = wirePath;
        this.visibility = visibility;
        directoryCount++;
        return ValueTask.CompletedTask;
    }

    public ValueTask BeginFileAsync(PeerBrowseWireFile file, CancellationToken cancellationToken = default)
    {
        EnsureWritable(cancellationToken);
        ArgumentNullException.ThrowIfNull(file);
        if (!skippingDirectory && (directoryIdentity is null || directoryWirePath is null))
            throw Invalid("a file appeared before its directory");
        if (this.file is not null)
            throw Invalid("a new file began before the previous file ended");
        if (file.AttributeCount < 0)
            throw Invalid("file attribute count cannot be negative");
        this.file = file;
        attributes.Clear();
        attributeCount = 0;
        if (skippingDirectory)
        {
            skippedFiles++;
            return ValueTask.CompletedTask;
        }
        invalidName = !PeerBrowsePath.TryResolveFile(directoryIdentity!, directoryWirePath!, file.Filename, out filePath);
        extension = PeerBrowsePath.FileExtension(file.Extension);
        return ValueTask.CompletedTask;
    }

    public ValueTask AddAttributeAsync(PeerBrowseWireAttribute attribute, CancellationToken cancellationToken = default)
    {
        EnsureWritable(cancellationToken);
        if (file is null)
            throw Invalid("a file attribute appeared outside a file");
        if (attributeCount >= file.AttributeCount)
            throw Invalid("a file contained more attributes than declared");
        Span<byte> pair = attributes.GetSpan(8);
        BinaryPrimitives.WriteInt32LittleEndian(pair, attribute.Type);
        BinaryPrimitives.WriteInt32LittleEndian(pair[4..], attribute.Value);
        attributes.Advance(8);
        attributeCount++;
        return ValueTask.CompletedTask;
    }

    public ValueTask EndFileAsync(CancellationToken cancellationToken = default)
    {
        EnsureWritable(cancellationToken);
        if (file is null)
            throw Invalid("a file ended before it began");
        if (attributeCount != file.AttributeCount)
            throw Invalid("a file contained fewer attributes than declared");
        PeerBrowseWireFile ended = file;
        file = null;
        if (skippingDirectory)
            return ValueTask.CompletedTask;
        // A garbled size or code costs only that value.
        long size = Math.Max(0, ended.Size);
        int code = ended.Code is >= byte.MinValue and <= byte.MaxValue ? ended.Code : 1;
        bool locked = visibility == PeerShareVisibility.Locked;
        if (invalidName)
        {
            // Shown under its own folder so the user knows it exists, but never
            // turned into a path: its name would point somewhere else.
            string name = ended.Filename.Length == 0 ? "(no name)" : PeerIdentityValidator.ToDisplayText(ended.Filename);
            if (builder.AddFile(directoryId, name, null, size, extension, code, attributes.WrittenSpan, locked, invalidName: true))
                invalidFileNames++;
            else
                duplicateFiles++;
            return ValueTask.CompletedTask;
        }
        if (builder.AddFile(directoryId, filePath.LeafName, filePath.WireOverride, size, extension, code, attributes.WrittenSpan, locked))
        {
            fileCount++;
            totalBytes = PeerBrowseArtifact.Sum(totalBytes, size);
        }
        else
            duplicateFiles++;
        return ValueTask.CompletedTask;
    }

    public async ValueTask CompleteAsync(CancellationToken cancellationToken = default)
    {
        EnsureWritable(cancellationToken);
        if (file is not null)
            throw Invalid("the response ended before the current file ended");
        directoryIds.Clear();
        directoryIds.TrimExcess();
        builder.Complete(cancellationToken);
        builder.Dispose();
        await store.PromoteAsync(resource, stagingPath,
            new(directoryCount, fileCount, totalBytes), Issues.UnreadableFileCount, cancellationToken).ConfigureAwait(false);
        completed = true;
    }

    public ValueTask DisposeAsync()
    {
        if (disposed)
            return ValueTask.CompletedTask;
        disposed = true;
        builder.Dispose();
        if (!completed)
            store.DeleteStagingBestEffort(stagingPath);
        return ValueTask.CompletedTask;
    }

    private void EnsureWritable(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(disposed, this);
        if (completed)
            throw new InvalidOperationException("The browse artifact is already complete.");
    }

    internal static PeerBrowseProtocolException Invalid(string detail)
        => new($"The peer returned an invalid browse response: {detail}.");
}
