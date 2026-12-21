using Sockseek.Api;
using Sockseek.Core.Events;
using Sockseek.Persistence.Write;
using Sockseek.Server.Persistence;
using Sockseek.Core.Snapshots;
using Sockseek.Core.Transfers.Uploads;

namespace Sockseek.Server;

internal readonly record struct TransferSummary(
    int Active, int Downloads, int Uploads, int Queued, int Failed,
    long DownloadRate, long UploadRate)
{
    public static TransferSummary Empty => default;
}

/// <summary>
/// The live transfer facts and their read revision have one mutation boundary.
/// EngineStateStore holds its gate; callers receive read-only dictionaries so a
/// new write path cannot silently bypass observation/freshness invalidation.
/// </summary>
internal sealed class TransferState(TimeProvider? clock = null)
{
    private readonly RateMeter downloadRate = new(clock ?? TimeProvider.System);
    private readonly RateMeter uploadRate = new(clock ?? TimeProvider.System);
    private readonly Dictionary<Guid, TransferReadSnapshot> active = [];
    private readonly Dictionary<Guid, SortedList<int, TransferAttemptHistoryDto>> attempts = [];
    private readonly Dictionary<Guid, TransferReadSnapshot> uploads = [];
    private readonly Dictionary<Guid, HashSet<Guid>> transfersByJob = [];
    private readonly Dictionary<TransferOwner, Counts> ownerCounts = [];
    private readonly HashSet<Guid> visibleWorkflows = [];
    private Counts totals;
    private readonly Guid epoch = Guid.NewGuid();
    private long revision;
    internal TransferPersistence? Persistence { get; set; }
    private readonly Dictionary<Guid, Guid> recordedUploadAttempts = [];
    private readonly Dictionary<Guid, AttemptAccounting> activeAttempts = [];
    private readonly Dictionary<Guid, PendingAttempt> pendingAttempts = [];
    private sealed record AttemptAccounting(Guid Id, long BaselineBytes);
    private sealed record PendingAttempt(TransferReadSnapshot Transfer, TransferAttemptHistoryDto Attempt,
        IReadOnlyList<TransferAccountingObservation>? Accounting);
    public IReadOnlyDictionary<Guid, TransferReadSnapshot> Active => active;
    public IReadOnlyDictionary<Guid, TransferReadSnapshot> Uploads => uploads;
    public IReadOnlyList<TransferReadSnapshot> ForJobs(IReadOnlySet<Guid> jobIds)
        => jobIds.Where(transfersByJob.ContainsKey).SelectMany(id => transfersByJob[id])
            .Select(id => active[id]).ToArray();
    public StateStreamPositionDto Position => new(epoch, revision);
    public TransferSummary Summary => new(totals.Active, totals.Downloads,
        totals.Uploads, totals.Queued, totals.Failed, downloadRate.BytesPerSecond, uploadRate.BytesPerSecond);

    /// <summary>The rates are still settling: they change with time alone, without another transfer event.</summary>
    public bool RatesMoving => downloadRate.Moving || uploadRate.Moving;

    public int AttemptCount => attempts.Count;
    public IReadOnlyList<TransferAttemptHistoryDto>? ReadAttempts(Guid id, int after, int limit)
        => attempts.TryGetValue(id, out var rows)
            ? rows.Values.Where(row => row.AttemptNumber > after).Take(limit).ToArray()
            : active.ContainsKey(id) || uploads.ContainsKey(id) ? [] : null;

    public TransferChange? ApplyDownload(TransferSnapshot source, bool terminal,
        DateTimeOffset? completedAt = null, string? failureMessage = null, CoreChange? context = null)
    {
        if (active.TryGetValue(source.Id, out var previous) && previous.Revision >= source.Revision) return null;
        var row = new TransferReadSnapshot(source, terminal, completedAt,
            failureMessage ?? (context is TransferOutputChangedChange ? previous?.FailureMessage : null), previous, retainedHistory: Persistence != null);
        var change = new TransferChange(row);
        if (previous is not null && Counted(row.WorkflowId)) downloadRate.Add(row.BytesTransferred - previous.BytesTransferred);
        UpsertActive(row, change.Added);
        // A place in a peer's queue is not stored: thousands of queued files
        // report theirs every few minutes.
        bool positionOnly = previous is not null && row.DiffersOnlyInQueuePosition(previous);
        if (Persistence is { } writer && !positionOnly)
        {
            bool metadataOnly = context is TransferOutputChangedChange;
            var occurredAt = context?.OccurredAtUtc ?? completedAt ?? source.LastProgressAtUtc
                ?? source.StartedAtUtc ?? source.RequestedAtUtc ?? DateTimeOffset.UtcNow;
            PendingAttempt? final = null;
            if (row.IsTerminal && !metadataOnly) pendingAttempts.Remove(source.Id, out final);
            writer.Write(row, occurredAt, row.IsTerminal ? PersistenceMutationPriority.Terminal
                : context is DownloadProgressedChange ? PersistenceMutationPriority.Progress
                : previous is null ? PersistenceMutationPriority.Structural : PersistenceMutationPriority.Ordinary,
                final?.Attempt, metadataOnly ? null : final?.Accounting ?? Accounting(source, occurredAt), metadataOnly);
        }
        return change;
    }

    public TransferChange? ApplyUpload(UploadTransferSnapshot source)
    {
        if (uploads.TryGetValue(source.TransferId, out var previous) && previous.Revision >= source.Revision) return null;
        // Queued uploads are readable but absent from the compact daemon stream.
        // Their first replicated state needs a complete row, not a progress patch.
        active.TryGetValue(source.TransferId, out var previousActive);
        var row = new TransferReadSnapshot(source, previousActive);
        if (ToUploadAttempt(source) is { } attempt) RecordAttempt(attempt);
        bool replicated = source.State != UploadTransferState.Queued
            && (row.IsTerminal || source.Attempt is not null || active.ContainsKey(source.TransferId));
        var change = new TransferChange(row);
        if (previous is not null && Counted(row.WorkflowId)) uploadRate.Add(row.BytesTransferred - previous.BytesTransferred);
        UpsertUpload(row, replicated, change.Added);
        if (Persistence is { } writer)
        {
            var occurredAt = source.FinishedAtUtc ?? source.LastProgressAtUtc
                ?? source.Attempt?.StartedAtUtc ?? source.RequestedAtUtc;
            IReadOnlyList<TransferAccountingObservation>? accounting = source.Attempt is { } currentAttempt
                ? [new(currentAttempt.AttemptId, source.Revision, occurredAt, Math.Max(0, currentAttempt.BytesTransferred))]
                : null;
            writer.Write(row, occurredAt, row.IsTerminal ? PersistenceMutationPriority.Terminal
                : source.State == UploadTransferState.Queued ? PersistenceMutationPriority.Structural
                : source.State == UploadTransferState.InProgress ? PersistenceMutationPriority.Progress
                : PersistenceMutationPriority.Ordinary, row.IsTerminal ? LatestAttempt(row.TransferId) : null, accounting);
            if (row.IsTerminal) recordedUploadAttempts.Remove(row.TransferId);
            else if (source.Attempt is { } started && recordedUploadAttempts.GetValueOrDefault(row.TransferId) != started.AttemptId
                && writer.WriteAttempt(row, LatestAttempt(row.TransferId)!, accounting))
                recordedUploadAttempts[row.TransferId] = started.AttemptId;
        }
        return replicated ? change : null;
    }

    // Called only while gate is held. Attempt revisions are independent of the
    // transfer revision; a late older notification must not restore Started.
    private bool RecordAttempt(TransferAttemptHistoryDto attempt)
    {
        if (!attempts.TryGetValue(attempt.TransferId, out var rows))
            attempts.Add(attempt.TransferId, rows = new());
        if (rows.TryGetValue(attempt.AttemptNumber, out var previous) && previous.Revision >= attempt.Revision)
            return false;
        rows[attempt.AttemptNumber] = attempt;
        return true;
    }

    public void StartAttempt(TransferAttemptStartedChange change)
    {
        var attempt = new TransferAttemptHistoryDto(change.AttemptId, change.Transfer.Id,
            change.AttemptNumber, change.Source, TransferAttemptState.Started, change.Transfer.Username,
            change.Transfer.RemotePath, change.OutputPath, change.OccurredAtUtc, null, Api.TransferFailureReason.None, null, change.AttemptRevision, TransferCancellationSource.None);
        if (!RecordAttempt(attempt)) return;
        if (pendingAttempts.Remove(change.Transfer.Id, out var pending))
            Persistence?.WriteAttempt(pending.Transfer, pending.Attempt, pending.Accounting);
        if (Persistence is { } writer)
        {
            activeAttempts[change.Transfer.Id] = new(change.AttemptId, change.Transfer.BytesTransferred);
            writer.WriteAttempt(new(change.Transfer), attempt, Accounting(change.Transfer, change.OccurredAtUtc));
        }
    }

    private IReadOnlyList<TransferAccountingObservation>? Accounting(TransferSnapshot transfer, DateTimeOffset occurredAt)
        => activeAttempts.TryGetValue(transfer.Id, out var attempt)
            ? [new(attempt.Id, transfer.Revision, occurredAt, Math.Max(0, transfer.BytesTransferred - attempt.BaselineBytes))]
            : null;

    public TransferAttemptHistoryDto? LatestAttempt(Guid transferId)
        => attempts.TryGetValue(transferId, out var rows) && rows.Count > 0
            ? rows.Values[^1] : null;

    private static TransferAttemptHistoryDto? ToUploadAttempt(UploadTransferSnapshot transfer)
    {
        if (transfer.Attempt is not { } attempt)
            return null;

        bool terminal = transfer.State is UploadTransferState.Completed
            or UploadTransferState.Cancelled
            or UploadTransferState.Failed
            or UploadTransferState.Interrupted;
        TransferAttemptState state = terminal
            ? transfer.State switch
            {
                UploadTransferState.Completed => TransferAttemptState.Completed,
                UploadTransferState.Cancelled => TransferAttemptState.Cancelled,
                UploadTransferState.Interrupted => TransferAttemptState.Interrupted,
                _ => TransferAttemptState.Failed,
            }
            : TransferAttemptState.Started;
        return new TransferAttemptHistoryDto(
            attempt.AttemptId,
            transfer.TransferId,
            attempt.Number,
            TransferSource.SoulseekPeer,
            state,
            transfer.Username,
            transfer.RemotePath,
            null,
            attempt.StartedAtUtc,
            terminal
                ? attempt.FinishedAtUtc ?? transfer.FinishedAtUtc
                : null,
            transfer.FailureReason.ToServer(),
            transfer.FailureMessage,
            transfer.Revision,
            transfer.CancellationSource.ToServer());
    }

    public void CompleteAttempt(
        TransferSnapshot transfer,
        Guid attemptId,
        int attemptNumber,
        long attemptRevision,
        DateTimeOffset occurredAtUtc,
        TransferAttemptState state,
        Api.TransferFailureReason failureReason,
        string? failureMessage,
        TransferCancellationSource cancellationSource)
    {
        var previous = attempts.GetValueOrDefault(transfer.Id)?.GetValueOrDefault(attemptNumber);
        var attempt = new TransferAttemptHistoryDto(
            attemptId,
            transfer.Id,
            attemptNumber,
            transfer.Source,
            state,
            transfer.Username,
            transfer.RemotePath,
            transfer.LocalPath ?? previous?.OutputPath,
            previous is { AttemptId: var previousId } && previousId == attemptId
                ? previous.StartedAtUtc
                : occurredAtUtc,
            occurredAtUtc,
            failureReason,
            failureMessage,
            attemptRevision,
            cancellationSource);
        if (!RecordAttempt(attempt)) return;
        var accounting = Accounting(transfer, occurredAtUtc);
        if (activeAttempts.GetValueOrDefault(transfer.Id)?.Id == attemptId)
        {
            activeAttempts.Remove(transfer.Id);
            if (Persistence is not null) pendingAttempts[transfer.Id] = new(new(transfer), attempt, accounting);
        }
        else Persistence?.WriteAttempt(new(transfer), attempt);
    }

    // The global snapshot contains unowned transfers and live workflows only.
    // Retiring/reappearing a workflow adjusts its group in O(1), without
    // visiting its files or changing ownership of the underlying transfer facts.
    public void SetWorkflowVisible(Guid workflowId, bool visible)
    {
        bool changed = visible ? visibleWorkflows.Add(workflowId) : visibleWorkflows.Remove(workflowId);
        if (changed && ownerCounts.TryGetValue(new(workflowId), out var counts))
        {
            totals.Add(counts, visible ? 1 : -1);
        }
    }
    // Subscribers buffer facts only. Reads and transport publication run after
    // the engine gate is released, on the existing broadcaster's coalesced wake.
    public event Action<TransferReadChange>? Changed;

    private void UpsertActive(TransferReadSnapshot row, bool structural)
    {
        active.TryGetValue(row.TransferId, out var previous);
        active[row.TransferId] = row;
        IndexJob(previous, row);
        ReplaceCounts(previous, row);
        Publish(previous, row, structural);
    }
    private void UpsertUpload(TransferReadSnapshot row, bool replicated, bool structural)
    {
        uploads.TryGetValue(row.TransferId, out var previous);
        uploads[row.TransferId] = row;
        if (replicated)
        {
            active.TryGetValue(row.TransferId, out var previousActive);
            active[row.TransferId] = row;
            IndexJob(previousActive, row);
            ReplaceCounts(previousActive, row);
        }
        Publish(previous, row, structural);
    }
    public TransferReadSnapshot? Remove(Guid id)
    {
        uploads.Remove(id, out var upload);
        active.Remove(id, out var current);
        attempts.Remove(id);
        activeAttempts.Remove(id);
        recordedUploadAttempts.Remove(id);
        if (pendingAttempts.Remove(id, out var pending))
            Persistence?.WriteAttempt(pending.Transfer, pending.Attempt, pending.Accounting);
        if (current is not null)
        {
            IndexJob(current, null);
            ReplaceCounts(current, null);
        }
        var previous = current ?? upload;
        if (previous is not null) Publish(previous, null, false);
        return previous;
    }
    public void MarkHistoryChanged() => Publish(null, null, true);

    private void IndexJob(TransferReadSnapshot? previous, TransferReadSnapshot? current)
    {
        if (previous?.JobId == current?.JobId) return;
        if (previous?.JobId is Guid oldJob && transfersByJob.TryGetValue(oldJob, out var oldRows))
        {
            oldRows.Remove(previous.TransferId);
            if (oldRows.Count == 0) transfersByJob.Remove(oldJob);
        }
        if (current?.JobId is Guid job)
        {
            if (!transfersByJob.TryGetValue(job, out var rows)) transfersByJob[job] = rows = [];
            rows.Add(current.TransferId);
        }
    }

    private void ReplaceCounts(TransferReadSnapshot? previous, TransferReadSnapshot? current)
    {
        Counts before = previous is null ? default : Counts.From(previous);
        Counts after = current is null ? default : Counts.From(current);
        if (previous?.WorkflowId == current?.WorkflowId && before == after) return;
        if (previous != null) Add(previous.WorkflowId, before, -1);
        if (current != null) Add(current.WorkflowId, after, 1);
    }

    private void Add(Guid? workflowId, Counts contribution, int sign)
    {
        var owner = new TransferOwner(workflowId);
        Counts counts = ownerCounts.GetValueOrDefault(owner);
        counts.Add(contribution, sign);
        if (counts.Rows == 0) ownerCounts.Remove(owner);
        else ownerCounts[owner] = counts;
        if (Counted(owner.WorkflowId))
        {
            totals.Add(contribution, sign);
        }
    }

    // The totals are those of the daemon's live workflows, and of transfers outside any.
    private bool Counted(Guid? workflowId) => workflowId is null || visibleWorkflows.Contains(workflowId.Value);

    private readonly record struct TransferOwner(Guid? WorkflowId);

    private record struct Counts
    {
        public int Rows, Active, Downloads, Uploads, Queued, Failed;

        public static Counts From(TransferReadSnapshot row)
        {
            bool active = !row.IsTerminal;
            bool download = active && row.Direction == TransferDirection.Download;
            bool upload = active && row.Direction == TransferDirection.Upload;
            return new()
            {
                Rows = 1, Active = active ? 1 : 0, Downloads = download ? 1 : 0, Uploads = upload ? 1 : 0,
                Queued = active && TransferReadModel.IsQueued(row.Phase) ? 1 : 0,
                Failed = row.TerminalOutcome == TransferTerminalOutcome.Failed ? 1 : 0,
            };
        }

        public void Add(Counts value, int sign)
        {
            Rows += sign * value.Rows; Active += sign * value.Active;
            Downloads += sign * value.Downloads; Uploads += sign * value.Uploads;
            Queued += sign * value.Queued; Failed += sign * value.Failed;
        }
    }

    /// <summary>
    /// Throughput from the bytes that arrived, over the last whole seconds. The sum of the
    /// transfers' own speeds is that of whichever move at one instant: nothing between two
    /// files of a fast download. A new attempt starts over at zero bytes and counts from there.
    /// </summary>
    private sealed class RateMeter(TimeProvider clock)
    {
        private const int Window = 3;
        // One count per second, the running second included.
        private readonly long[] seconds = new long[Window + 1];
        private long newest = long.MinValue;

        public void Add(long bytes)
        {
            if (bytes <= 0) return;
            seconds[Advance() % seconds.Length] += bytes;
        }

        public long BytesPerSecond
        {
            get
            {
                long now = Advance(), sum = 0;
                for (long second = Math.Max(0, now - Window); second < now; second++) sum += seconds[second % seconds.Length];
                return sum / Window;
            }
        }

        public bool Moving
        {
            get
            {
                Advance();
                return seconds.Any(count => count != 0);
            }
        }

        // Clears the seconds that have begun since the last look.
        private long Advance()
        {
            long now = clock.GetTimestamp() / clock.TimestampFrequency;
            if (newest == long.MinValue || now - newest >= seconds.Length) Array.Clear(seconds);
            else for (long second = newest + 1; second <= now; second++) seconds[second % seconds.Length] = 0;
            newest = Math.Max(newest, now);
            return now;
        }
    }
    private void Publish(TransferReadSnapshot? previous, TransferReadSnapshot? current, bool structural)
    {
        revision++;
        Changed?.Invoke(new(previous, current, structural, revision));
    }
}

internal readonly record struct TransferReadChange(
    TransferReadSnapshot? Previous, TransferReadSnapshot? Current, bool Structural, long Revision);
