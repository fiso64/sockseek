using System.Collections.Concurrent;
using System.Threading.Channels;
using Sockseek.Api;
using Sockseek.Core;
using Sockseek.Persistence.Wishlists;

namespace Sockseek.Server.Wishlists;

/// <summary>Keeps the file of every exported wishlist up to date. What was asked for together is written once.</summary>
internal sealed class WishlistExports(PathVariableContext pathVariables, ILogger logger)
{
    // One request stands for every change until the files are next written.
    private readonly Channel<bool> due = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly ConcurrentDictionary<Guid, string> errors = [];

    public void Request() => due.Writer.TryWrite(true);

    /// <summary>Tries again what could not be written.</summary>
    public void RetryFailed()
    {
        if (!errors.IsEmpty) Request();
    }

    /// <summary>Why a wishlist's file could not be written the last time; null while it is up to date.</summary>
    public string? ErrorOf(Guid wishlistId) => errors.GetValueOrDefault(wishlistId);

    /// <summary>Writes a new export before its path is saved, so that a path that cannot be used is refused.</summary>
    public async Task StartAsync(WishlistStore store, StoredWishlist wishlist, CancellationToken ct)
    {
        if (wishlist.ExportPath is not { } path) return;
        if (!Path.IsPathRooted(Utils.ExpandVariables(path, pathVariables)))
            throw new ArgumentException("The export path must be a full path on the daemon's machine.");
        string full = FullPath(path);
        if ((await store.ReadExportsAsync(ct)).FirstOrDefault(other => other.WishlistId != wishlist.Id && FullPath(other.Path) == full) is { } taken)
            throw new ArgumentException($"The wishlist '{taken.Name}' is already exported to this file.");
        foreach (var other in await store.ReadWishlistsAsync(ct))
            if ((await store.ReadItemsAsync(other.Id, ct)).Any(item => item.IsSource && Reads(WishlistService.ReadRequest(item.RequestJson).Job, full)))
                throw new ArgumentException($"The wishlist '{other.Name}' reads this file. Choose another path to export to.");
        try { await WriteAsync(store, new(wishlist.Id, wishlist.Name, wishlist.Notes, path), ct); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new ArgumentException($"The export could not be written: {exception.Message}");
        }
        errors.TryRemove(wishlist.Id, out _);
    }

    /// <summary>Refuses a source that is itself an export: it would list what is wanted because it lists it.</summary>
    public async Task CheckSourceAsync(WishlistStore store, ExtractJobDraftDto source, CancellationToken ct)
    {
        if ((await store.ReadExportsAsync(ct)).FirstOrDefault(export => Reads(source, FullPath(export.Path))) is { } exported)
            throw new ArgumentException($"The wishlist '{exported.Name}' is exported to this file, so it cannot be read as a source.");
    }

    /// <param name="errorsChanged">Called after a file could not be written, or could be again.</param>
    public async Task RunAsync(WishlistStore store, Func<Task> errorsChanged, CancellationToken ct)
    {
        await foreach (bool _ in due.Reader.ReadAllAsync(ct))
        {
            try
            {
                var exports = await store.ReadExportsAsync(ct);
                bool changed = false;
                // Deleted, or not exported any more.
                foreach (Guid gone in errors.Keys.Except(exports.Select(export => export.WishlistId)).ToArray())
                    changed |= errors.TryRemove(gone, out string? _);
                foreach (var export in exports) changed |= await UpdateAsync(store, export, ct);
                if (changed) await errorsChanged();
            }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                logger.LogError(exception, "Could not export the wishlists");
            }
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
    }

    /// <returns>Whether its error changed.</returns>
    private async Task<bool> UpdateAsync(WishlistStore store, WishlistExport export, CancellationToken ct)
    {
        try
        {
            await WriteAsync(store, export, ct);
            return errors.TryRemove(export.WishlistId, out _);
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            string? known = ErrorOf(export.WishlistId);
            if (known == exception.Message) return false;
            // Logged once, however often it is tried again: the message can name a temporary file, and so differ each time.
            if (known == null) logger.LogWarning(exception, "Wishlist {WishlistId} could not be exported", export.WishlistId);
            errors[export.WishlistId] = exception.Message;
            return true;
        }
    }

    private async Task WriteAsync(WishlistStore store, WishlistExport export, CancellationToken ct)
        => WishlistExportFile.Write(FullPath(export.Path), WishlistExportFile.Render(export.Notes,
            (await store.ReadWantedRequestsAsync(export.WishlistId, ct)).Select(request => WishlistService.ReadRequest(request).Job)));

    private string FullPath(string path) => Path.GetFullPath(Utils.ExpandVariables(path, pathVariables));

    private bool Reads(JobDraftDto job, string fullPath)
        => job is ExtractJobDraftDto { InputText: null, Input.Length: > 0 } source && !source.Input.IsInternetUrl()
            && Path.IsPathRooted(Utils.ExpandVariables(source.Input, pathVariables)) && FullPath(source.Input) == fullPath;
}
