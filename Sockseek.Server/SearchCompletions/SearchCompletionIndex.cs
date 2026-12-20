using System.IO.Compression;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Sockseek.Api;

namespace Sockseek.Server.SearchCompletions;

/// <summary>
/// Keeps the suggestion index in the data directory matching the latest release of
/// sockseek-search-index: the standard files, plus the long tail for the full index,
/// plus the relations between its artists, albums and tracks when those are wanted, which need the full index.
/// Nothing is downloaded until an index is chosen, in the web UI or the settings.
/// </summary>
/// <remarks>
/// Each release has a manifest per index format; a daemon reads only the format it
/// understands, so a release that changes the format leaves older daemons on their
/// last index. Files are decompressed beside their place and checked, and replace it
/// together once all have arrived, so a failed download leaves the index as it was and
/// the relations never meet files of another release. The record of what is installed
/// names a file only while it is in place.
/// </remarks>
public sealed class SearchCompletionIndex(
    IOptions<ServerOptions> options,
    EngineStateStore state,
    ILogger<SearchCompletionIndex> logger,
    string directory,
    HttpMessageHandler? handler = null) : BackgroundService
{
    internal const int Format = 4;
    // Each index holds the ones before it; the last is the full index with its relations.
    private static readonly string[] Indexes = ["standard", "full", "relations"];
    private const string Releases = "https://github.com/fiso64/sockseek-search-index/releases/";
    private const string InstalledFile = "installed.json";
    private static readonly TimeSpan Interval = TimeSpan.FromHours(24);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(500);
    // A whole file may take hours on a slow line; a connection that stops delivering is given up.
    private static readonly TimeSpan StallTimeout = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ManifestTimeout = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly HttpClient http = CreateClient(handler);
    private readonly SemaphoreSlim wake = new(0);
    // Written by the sync loop only; the state published shows it.
    private SearchIndexDownloadDto? download;
    // The files the record names, for the state published from other threads.
    private volatile IReadOnlySet<string> recorded = new HashSet<string>();
    // The release each recorded file came from, for the status.
    private volatile IReadOnlyDictionary<string, string> releases = new Dictionary<string, string>();
    // A check that left the chosen index unusable for want of the manifest or of a finished swap.
    private bool retrySoon;
    // The running check, which a different choice of index stops.
    private readonly Lock syncLock = new();
    private CancellationTokenSource? sync;

    /// <summary>
    /// Checks again soon: to retry a failed download, or when the index has gone missing. Wakes while a check is pending or running add at most one more check.
    /// </summary>
    public void Wake()
    {
        lock (wake)
            if (wake.CurrentCount == 0)
                wake.Release();
    }

    /// <summary>
    /// Follows a settings change: one that chooses another index, or turns suggestions or relations on or off, stops the
    /// running check and starts over; one that leaves the files as they are, such as of covers, or of suggestions
    /// while relations keep the index, only updates the published state.
    /// </summary>
    public void OptionsChanged(ServerOptions previous, ServerOptions current)
    {
        if (Choice(previous) == Choice(current))
        {
            if (previous.WebUi != current.WebUi)
                Publish();
            return;
        }
        lock (syncLock)
            sync?.Cancel();
        Wake();
    }

    /// <summary>What each index costs to download and keep, from the latest release.</summary>
    public async Task<SearchIndexSizesDto> GetSizesAsync(CancellationToken cancellationToken)
    {
        Manifest manifest = await FetchManifestAsync(cancellationToken).ConfigureAwait(false);
        SearchIndexSizeDto Size(IEnumerable<ManifestFile> files)
            => new(files.Sum(file => file.DownloadBytes), files.Sum(file => file.DiskBytes));
        return new(Size(Included(manifest, "standard")), Size(Included(manifest, "full")));
    }

    /// <summary>What is installed, or null while no index is.</summary>
    public SearchIndexStatusDto? GetStatus()
    {
        IReadOnlySet<string> files = recorded;
        if (!IsInstalled(["index.db"]))
            return null;
        IReadOnlyDictionary<string, string> from = releases;
        return new(
            IsInstalled(RelationsFiles) ? "relations" : IsInstalled(["index.db", "long-tail.db"]) ? "full" : "standard",
            from.GetValueOrDefault("index.db"),
            IsInstalled(["recent.db"]) ? from.GetValueOrDefault("recent.db") : null,
            files.Sum(file => new FileInfo(Path.Combine(directory, file)) is { Exists: true } info ? info.Length : 0));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                using var running = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                lock (syncLock)
                    sync = running;
                try
                {
                    await SyncAsync(running.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (running.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
                {
                    // Another index was chosen meanwhile; the next check works towards it.
                    download = null;
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    Fail(exception, "Could not update the search index");
                }
                finally
                {
                    lock (syncLock)
                        sync = null;
                }
                await wake.WaitAsync(retrySoon ? RetryInterval : Interval, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    // The index suggestions use, or null while they are off.
    private static string? Choice(ServerOptions options)
        => options.IndexRelations ? "relations" : options.WebUi.SearchCompletions ? options.WebUi.SearchCompletionIndex : null;

    /// <summary>Downloads what the chosen index lacks and removes what it no longer needs: everything while suggestions and relations are off.</summary>
    internal async Task SyncAsync(CancellationToken cancellationToken)
    {
        retrySoon = false;
        string? index = Choice(options.Value);
        Installed installed = ReadInstalled();
        // Without an index on disk, a chosen one shows as starting at once, not after the manifest arrives.
        bool complete = index == "relations" ? IsInstalled(RelationsFiles) : OnDisk("index.db");
        if (index is not null && (download is null || download.Error is not null) && !complete)
            download = new(0, 0);
        Publish();
        if (index is null)
        {
            RemoveExcept(installed, []);
            return;
        }
        Manifest manifest;
        try
        {
            manifest = await FetchManifestAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (SearchCompletionWarning.IsUnreachable(exception, cancellationToken))
        {
            // An installed index keeps working offline; only a missing one makes this a failure.
            if (complete)
            {
                download = null;
                Publish();
                logger.LogDebug(exception, "Could not check for a newer search index");
                return;
            }
            Fail(exception, "Could not read the search index manifest");
            retrySoon = true;
            return;
        }

        List<ManifestFile> wanted = Included(manifest, index).ToList();
        RemoveExcept(installed, wanted.Select(file => file.Name));
        // An installed file the release still has is that release's file, whichever record installed it.
        List<ManifestFile> unnamed = wanted.Where(file => installed.Files.GetValueOrDefault(file.Name) == file.Sha256
            && installed.Releases!.GetValueOrDefault(file.Name) != file.Release).ToList();
        foreach (ManifestFile file in unnamed)
            installed.Releases![file.Name] = file.Release;
        if (unnamed.Count > 0)
            WriteInstalled(installed);
        List<ManifestFile> missing = wanted
            .Where(file => installed.Files.GetValueOrDefault(file.Name) != file.Sha256 || !File.Exists(Path.Combine(directory, file.Name)))
            .ToList();
        // Installed relations must match the index they were built with, so everything is replaced together. With none
        // installed, the index comes first: suggestions neither wait for the relations nor fail with them.
        IEnumerable<List<ManifestFile>> sets = IsInstalled(["relations.db"]) ? [missing]
            : [missing.Where(file => file.Index != "relations").ToList(), missing.Where(file => file.Index == "relations").ToList()];
        foreach (List<ManifestFile> set in sets.Where(set => set.Count > 0))
            if (!await InstallAsync(set, manifest, installed, cancellationToken).ConfigureAwait(false))
                return;
        download = null;
        Publish();
    }

    /// <summary>Downloads files and puts them in place as one set. False when that failed, which is then published.</summary>
    private async Task<bool> InstallAsync(List<ManifestFile> missing, Manifest manifest, Installed installed, CancellationToken cancellationToken)
    {
        long total = missing.Sum(file => file.DownloadBytes);
        long started = TimeProvider.System.GetTimestamp();
        logger.LogInformation("Downloading search index {Version}: {Files}, {Bytes} bytes",
            manifest.Version, string.Join(", ", missing.Select(file => file.Name)), total);
        long done = 0;
        download = new(0, total);
        Publish();
        Directory.CreateDirectory(directory);
        try
        {
            try
            {
                foreach (ManifestFile file in missing)
                {
                    await FetchAsync(file, done, total, cancellationToken).ConfigureAwait(false);
                    done += file.DownloadBytes;
                }
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                Fail(exception, $"Could not download search index {manifest.Version}");
                return false;
            }
            try
            {
                // The record lets go of the files first, so a swap cut short leaves them missing rather than mixed.
                foreach (ManifestFile file in missing)
                {
                    installed.Files.Remove(file.Name);
                    installed.Releases!.Remove(file.Name);
                }
                WriteInstalled(installed);
                foreach (ManifestFile file in missing)
                {
                    string path = Path.Combine(directory, file.Name);
                    // Suggestions read the file through pooled connections; let them go before replacing it.
                    SearchCompletionService.Release(path);
                    File.Move(path + ".part", path, overwrite: true);
                    // A query that opened the old file meanwhile would keep it alive in the pool.
                    SearchCompletionService.Release(path);
                    installed.Files[file.Name] = file.Sha256;
                    installed.Releases![file.Name] = file.Release;
                }
                WriteInstalled(installed with { Version = manifest.Version });
            }
            catch (Exception exception)
            {
                Fail(exception, $"Could not install search index {manifest.Version}");
                retrySoon = true;
                return false;
            }
        }
        finally
        {
            foreach (ManifestFile file in missing)
                File.Delete(Path.Combine(directory, file.Name) + ".part");
        }
        logger.LogInformation("Installed search index {Version} in {Duration}: {Files}", manifest.Version,
            TimeProvider.System.GetElapsedTime(started), string.Join(", ", missing.Select(file => file.Name)));
        return true;
    }

    /// <summary>Downloads a file and checks it, leaving it beside its place as its .part.</summary>
    private async Task FetchAsync(ManifestFile file, long done, long total, CancellationToken cancellationToken)
    {
        string part = Path.Combine(directory, file.Name) + ".part", packed = Path.Combine(directory, file.Name) + ".br.part";
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            // The download writes the packed file at network speed while unpacking follows it, so the
            // progress reaches its end when the download does even if the disk is still catching up.
            // Unbuffered, so every byte counted as written is in the file for the reader.
            var growing = new GrowingFile(new FileStream(packed, FileMode.Create, FileAccess.Write, FileShare.Read | FileShare.Delete, bufferSize: 0));
            Task downloading = StopOtherOnFailure(DownloadAsync(file, growing, done, total, stop.Token), stop);
            Task unpacking = StopOtherOnFailure(UnpackAsync(packed, growing, part, file, stop.Token), stop);
            try
            {
                await Task.WhenAll(downloading, unpacking).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // One side stopped the other: report what went wrong rather than the stop.
                Exception? cause = downloading.Exception?.InnerException ?? unpacking.Exception?.InnerException;
                if (cause is null) throw;
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(cause);
            }
        }
        finally
        {
            File.Delete(packed);
        }
    }

    private static async Task StopOtherOnFailure(Task task, CancellationTokenSource stop)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            stop.Cancel();
            throw;
        }
    }

    private async Task DownloadAsync(ManifestFile file, GrowingFile growing, long done, long total, CancellationToken cancellationToken)
    {
        await using FileStream output = growing.Output;
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stall.CancelAfter(StallTimeout);
        try
        {
            using HttpResponseMessage response = await http.GetAsync($"{Releases}download/{Uri.EscapeDataString(file.Release)}/{Uri.EscapeDataString(file.Asset)}",
                HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using Stream body = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
            byte[] buffer = new byte[1 << 20];
            long received = 0, lastReport = 0;
            int read;
            while ((read = await body.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) > 0)
            {
                stall.CancelAfter(StallTimeout);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                received += read;
                growing.Grew(received);
                if (TimeProvider.System.GetElapsedTime(lastReport) >= ProgressInterval)
                {
                    lastReport = TimeProvider.System.GetTimestamp();
                    download = new(done + received, total);
                    Publish();
                }
            }
        }
        catch (OperationCanceledException) when (stall.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new IOException("The download stalled.");
        }
        growing.Complete();
        download = new(done + file.DownloadBytes, total, Unpacking: true);
        Publish();
    }

    private static async Task UnpackAsync(string packed, GrowingFile growing, string part, ManifestFile file, CancellationToken cancellationToken)
    {
        await using var input = new FileStream(packed, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
        await using var unpacked = new BrotliStream(new FollowingStream(input, growing, cancellationToken), CompressionMode.Decompress);
        await using FileStream output = File.Create(part);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[1 << 20];
        int read;
        while ((read = await unpacked.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
        if (!Convert.ToHexStringLower(hash.GetHashAndReset()).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{file.Name} does not match its checksum.");
    }

    private static IEnumerable<ManifestFile> Included(Manifest manifest, string index)
        => manifest.Files.Where(file => Array.IndexOf(Indexes, file.Index) <= Math.Max(0, Array.IndexOf(Indexes, index)));

    private void RemoveExcept(Installed installed, IEnumerable<string> wanted)
    {
        foreach (string name in installed.Files.Keys.Except(wanted).ToList())
        {
            string path = Path.Combine(directory, name);
            SearchCompletionService.Release(path);
            File.Delete(path);
            SearchCompletionService.Release(path);
            installed.Files.Remove(name);
            installed.Releases!.Remove(name);
            WriteInstalled(installed);
            logger.LogInformation("Removed {File} from the search index", name);
        }
    }

    private void Fail(Exception exception, string message)
    {
        logger.LogError(exception, "{Message}", message);
        download = new(download?.ReceivedBytes ?? 0, download?.TotalBytes ?? 0, exception.Message);
        Publish();
    }

    private void Publish()
    {
        WebUiOptions web = options.Value.WebUi;
        // Relations bring the full index, so there is nothing left to ask.
        string? index = options.Value.IndexRelations ? "full" : web.SearchCompletionIndex;
        // Once suggestions have their files, what is still coming is the relations' and shows with them.
        bool relationsOnly = options.Value.IndexRelations && OnDisk("index.db", "long-tail.db");
        state.UpdateSearchCompletions(web.SearchCompletions
            ? new(web.SearchCompletionCovers, index, File.Exists(Path.Combine(directory, "index.db")), index is null || relationsOnly ? null : download)
            : null, options.Value.IndexRelations ? new(IsInstalled(RelationsFiles), download) : null);
    }

    private static readonly string[] RelationsFiles = ["index.db", "long-tail.db", "relations.db"];
    private bool OnDisk(params string[] files) => files.All(file => File.Exists(Path.Combine(directory, file)));
    // In place and whole: files are recorded only as the set they were installed in.
    private bool IsInstalled(string[] files) => files.All(recorded.Contains) && OnDisk(files);

    private async Task<Manifest> FetchManifestAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ManifestTimeout);
        return await http.GetFromJsonAsync<Manifest>($"{Releases}latest/download/manifest-{Format}.json", Json, timeout.Token)
            .ConfigureAwait(false) ?? throw new JsonException("The manifest is empty.");
    }

    private Installed ReadInstalled()
    {
        Installed installed;
        try
        {
            using FileStream stream = File.OpenRead(Path.Combine(directory, InstalledFile));
            installed = JsonSerializer.Deserialize<Installed>(stream, Json) ?? new(Format, null, []);
            // A record written before releases were kept gets them at the next check.
            installed = installed with { Releases = installed.Releases ?? [] };
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            // Without a record, every file counts as missing and is downloaded again.
            installed = new(Format, null, [], []);
        }
        if (installed.Format != Format)
        {
            // Files of another format are not ones this daemon can read, so they do not wait for their replacements.
            RemoveExcept(installed, []);
            installed = new(Format, null, [], []);
        }
        Record(installed);
        return installed;
    }

    private void WriteInstalled(Installed installed)
    {
        string path = Path.Combine(directory, InstalledFile);
        File.WriteAllText(path + ".part", JsonSerializer.Serialize(installed, Json));
        File.Move(path + ".part", path, overwrite: true);
        Record(installed);
    }

    private void Record(Installed installed)
    {
        recorded = installed.Files.Keys.ToHashSet();
        releases = new Dictionary<string, string>(installed.Releases!);
    }

    private static HttpClient CreateClient(HttpMessageHandler? handler)
    {
        var client = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        client.Timeout = Timeout.InfiniteTimeSpan;
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Sockseek");
        return client;
    }

    /// <param name="Index">The smallest index that includes the file: standard, full for the long tail, or relations.</param>
    /// <param name="Release">The release whose assets hold the file: an unchanged file stays in the release that added it.</param>
    /// <param name="Asset">The compressed file's name among the release's assets.</param>
    private sealed record ManifestFile(string Name, string Index, string Release, string Asset, long DownloadBytes, long DiskBytes, string Sha256);
    private sealed record Manifest(string Version, List<ManifestFile> Files);
    /// <param name="Files">Each file in place, with its checksum.</param>
    /// <param name="Releases">The release each of those files came from.</param>
    private sealed record Installed(int Format, string? Version, Dictionary<string, string> Files, Dictionary<string, string>? Releases = null);

    /// <summary>A file being written, which a reader follows up to where the writer has got.</summary>
    private sealed class GrowingFile(FileStream output)
    {
        private readonly SemaphoreSlim grown = new(0);
        private long length;
        private bool complete;
        public FileStream Output => output;
        public long Length => Volatile.Read(ref length);
        public bool IsComplete => Volatile.Read(ref complete);
        public void Grew(long written) { Volatile.Write(ref length, written); Signal(); }
        public void Complete() { Volatile.Write(ref complete, true); Signal(); }
        public Task WaitAsync(CancellationToken cancellationToken) => grown.WaitAsync(cancellationToken);
        private void Signal()
        {
            lock (grown)
                if (grown.CurrentCount == 0)
                    grown.Release();
        }
    }

    /// <summary>Reads a growing file, waiting at its end until the writer adds more or finishes.</summary>
    private sealed class FollowingStream(FileStream input, GrowingFile file, CancellationToken stop) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => input.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (true)
            {
                // Completion is read before the length, so a finished writer's last bytes are never missed.
                bool complete = file.IsComplete;
                long available = file.Length - input.Position;
                if (available > 0)
                    return await input.ReadAsync(buffer[..(int)Math.Min(buffer.Length, available)], cancellationToken).ConfigureAwait(false);
                if (complete)
                    return 0;
                await file.WaitAsync(stop).ConfigureAwait(false);
            }
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) input.Dispose();
            base.Dispose(disposing);
        }
    }
}
