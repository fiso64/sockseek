using Sockseek.Api;
using Sockseek.Persistence.Read;
using Sockseek.Persistence.Write;
using Microsoft.Extensions.Logging.Abstractions;
using Sockseek.Core.Diagnostics;

namespace Sockseek.Server.Persistence;

public sealed record CombinedTransferAttemptPage(IReadOnlyList<TransferAttemptHistoryDto> Items, int? NextAttemptNumber);

/// <summary>Canonical current/retained transfer reads and displayed timeline scopes.</summary>
public sealed partial class TransferReadService(EngineStateStore live, DaemonRuntime? runtime,
    PersistenceCoordinator persistence, ILogger<TransferReadService>? logger = null)
{
    private readonly RepeatedWarningGate groupReadWarnings = new();
    public async Task<TransferTimelinePageDto> GetTransfersAsync(
        TransferQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        query = query with { FilterText = TransferTextFilter.Normalize(query.FilterText) };
        var transferIds = query.TransferIds as IReadOnlySet<Guid> ?? query.TransferIds?.ToHashSet();
        if (query.Limit < 1)
            throw new ArgumentOutOfRangeException(nameof(query.Limit));
        TransferHistoryReader.TransferCursorValue? boundary =
            TransferHistoryReader.DecodeCursor(query.Cursor);

        // Capture before either source: claiming a later commit could conceal
        // a completion in the gap between the HTTP read and live subscription.
        StateStreamPositionDto readPosition = live.GetReadPosition();
        var retainedCoverage = RetainedTransferCoverage();
        // Keep captured facts until membership is known. Wire metadata and
        // retained file attributes belong to the selected page, not every live row.
        var current = (transferIds is not null
            ? live.GetTransferFactsSnapshot(transferIds)
            : live.GetTransferPageCandidates(query.GroupRef, query.Direction, query.Username))
            .ToDictionary(row => row.TransferId);
        bool queueHasMore = false;
        if (query.GroupRef is null && transferIds is null
            && CanIncludeQueuedUploads(query)
            && runtime?.Sharing is { } sharing)
        {
            // The queue cannot filter by text, so a filtered read takes all of it.
            var queued = sharing.Uploads.GetNewestQueuePage(
                boundary is { } value ? DateTimeOffset.FromUnixTimeMilliseconds(value.CreatedAtUtc) : null,
                boundary?.Id, query.Limit == int.MaxValue || query.FilterText is not null ? int.MaxValue : query.Limit + 1,
                query.Username, query.FromUtc, query.ToUtc);
            queueHasMore = queued.NextTransferId != null;
            var queuedIds = queued.Items.Select(item => item.TransferId).ToHashSet();
            foreach (var row in live.GetTransferFactsSnapshot(queuedIds))
                if (!current.TryGetValue(row.TransferId, out var previous) || row.Revision > previous.Revision)
                    current[row.TransferId] = row;
        }
        var membershipQuery = query with { FromUtc = null, ToUtc = null };
        var candidates = current.Values.Select(row => new LiveTransferCandidate(
            row.TransferId, row.Revision, row.RequestedAtUtc?.ToUnixTimeMilliseconds() ?? 0,
            MatchesTransferFilter(row, membershipQuery))).ToArray();
        if (persistence.TransferHistory is not null && retainedCoverage.State != TransferCoverageState.Unavailable)
        {
            var retained = await persistence.TransferHistory.GetTransfersAsync(
                query with { LiveCandidates = candidates, LiveHasMore = queueHasMore }, cancellationToken).ConfigureAwait(false);
            var rows = retained.Items.ToDictionary(row => row.Id, TransferReadModel.FromRetained);
            foreach (Guid id in retained.TransferIds)
                if (current.TryGetValue(id, out var captured))
                {
                    if (rows.TryGetValue(id, out var newer) && newer.Revision > captured.Revision)
                        continue;
                    var row = captured.ToDto();
                    rows[id] = rows.TryGetValue(id, out var predecessor)
                        ? TransferReadModel.Merge(predecessor, row) : row;
                }
            return new(retained.TransferIds.Select(id => rows[id]).ToArray(), retained.NextCursor,
                retainedCoverage, readPosition);
        }

        var selected = current.Values.Where(row => MatchesTransferFilter(row, query, boundary))
            .OrderByDescending(row => row.RequestedAtUtc?.ToUnixTimeMilliseconds() ?? 0)
            .ThenByDescending(row => row.TransferId)
            .Take(query.Limit == int.MaxValue ? query.Limit : query.Limit + 1).ToArray();
        return ComposeTransferTimeline([], selected.Select(row => row.ToDto()).ToArray(), [],
            query.Limit, false, queueHasMore, retainedCoverage) with { ReadPosition = readPosition };
    }

    private static HashSet<TransferGroupKeyDto> TransferGroups(IEnumerable<TransferStateDto> rows)
        => rows.Where(row => row.Identity.GroupRef is not null)
            .Select(row => new TransferGroupKeyDto(
                Enum.Parse<TransferCommandDirection>(row.Identity.Direction, ignoreCase: true), row.Identity.Username, row.Identity.GroupRef!))
            .ToHashSet();

    private async Task<TransferGroupSummariesResponseDto> ReadRequestedTransferGroupSummariesAsync(
        IReadOnlyCollection<TransferGroupKeyDto> groups, string? filterText, CancellationToken cancellationToken)
    {
        using var activity = TransferReads.StartActivity("timeline.groups");
        activity?.SetTag("group.count", groups.Count);
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            return await GetTransferGroupSummariesAsync(groups.ToArray(), cancellationToken, filterText).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error);
            // Totals are optional metadata, not ownership of valid file rows.
            // Repeated observations must not flood logs during a storage outage.
            if (groupReadWarnings.TryAcquire(out long suppressed))
                ServerLogMessages.TransferGroupReadFailed(logger ?? NullLogger<TransferReadService>.Instance,
                    ex, activity?.TraceId.ToString() ?? Guid.NewGuid().ToString("N"), groups.Count,
                    (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, suppressed);
            return new([], new(TransferCoverageState.Unavailable,
                "Transfer folder totals could not be read."));
        }
    }

    /// <summary>
    /// What a timeline scope covers in visible history, once per transfer: stored
    /// rows, with live transfers taking the place of their stored revisions.
    /// Counted once, then kept by applying arrivals; a history change counts again.
    /// </summary>
    private sealed class ScopeTotals(TransferTimelineScopeDto scope)
    {
        public TransferTimelineScopeDto Scope => scope;
        public string Direction { get; } = scope.Direction.ToString();
        public Dictionary<string, long> FilesByUser = [];
        /// <summary>Transfers whose live revision is already counted.</summary>
        public HashSet<Guid> Counted = [];
        public TransferRetainedCoverageDto Coverage = new(TransferCoverageState.Unavailable);
        public TransferScopeTotalsDto? Published;

        public string? FilterText { get; } = TransferTextFilter.Normalize(scope.FilterText);

        public bool Covers(string rowDirection, string? username, string? groupRef)
            => string.Equals(rowDirection, Direction, StringComparison.OrdinalIgnoreCase)
                && (scope.Username is null || username == scope.Username)
                && (scope.GroupRef is null || groupRef == scope.GroupRef);

        public bool Covers(TransferReadSnapshot row)
            => Covers(row.Direction, row.Username, row.GroupRef) && row.MatchesText(FilterText);

        /// <summary>Count a live transfer in place of its stored row.</summary>
        public void Apply(TransferReadSnapshot row, TransferGroupMember? stored)
        {
            // A stored row the text filter leaves out was not counted either.
            if (!Counted.Add(row.TransferId) || !row.MatchesText(FilterText)) return;
            if (stored is not null) Add(stored, -1);
            Add(TransferReadModel.ForGroup(row, stored), 1);
        }

        private void Add(TransferGroupMember row, int sign)
        {
            if (row.RemovedAtUtc is not null || !Covers(row.Direction, row.Username, row.GroupRef)) return;
            FilesByUser[row.Username ?? ""] = FilesByUser.GetValueOrDefault(row.Username ?? "") + sign;
        }

        public TransferScopeTotalsDto ToDto() => Coverage.State == TransferCoverageState.Available
            ? new(FilesByUser.Values.Sum(), FilesByUser.Count(user => user.Key.Length > 0 && user.Value > 0), Coverage)
            : new(0, 0, Coverage);
    }

    /// <summary>
    /// Bring a reader's totals up to date: count again when asked, otherwise look
    /// up only the arrivals by key. Returns the totals when they changed. A failed
    /// read reports itself unavailable; the scope's rows do not depend on it.
    /// </summary>
    private async Task<TransferScopeTotalsDto?> UpdateScopeTotalsAsync(ScopeTotals totals, bool recount,
        IReadOnlyCollection<TransferReadSnapshot> arrivals, CancellationToken cancellationToken)
    {
        var coverage = RetainedTransferCoverage();
        recount |= coverage != totals.Coverage;
        if (!recount && arrivals.All(row => totals.Counted.Contains(row.TransferId))) return null;
        if (persistence.TransferHistory is not { } history || coverage.State == TransferCoverageState.Unavailable)
        {
            totals.Coverage = coverage.State == TransferCoverageState.Unavailable ? coverage
                : new(TransferCoverageState.Unavailable, "Transfer history is not stored.");
            return Publish();
        }
        using var activity = TransferReads.StartActivity(recount ? "timeline.totals" : "timeline.totals.arrivals");
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            if (recount)
            {
                var current = live.GetTransferScopeSnapshot(totals.Covers);
                var retained = await history.GetScopeProjectionAsync(totals.Direction, totals.Scope.Username, totals.Scope.GroupRef,
                    current.Select(row => row.TransferId).ToArray(), cancellationToken, totals.FilterText).ConfigureAwait(false);
                totals.FilesByUser = retained.FilesByUser.ToDictionary();
                totals.Counted = [];
                var stored = retained.OverlappingTransfers.ToDictionary(row => row.Id);
                foreach (var row in current) totals.Apply(row, stored.GetValueOrDefault(row.TransferId));
            }
            else
            {
                var added = arrivals.Where(row => !totals.Counted.Contains(row.TransferId)).ToArray();
                var stored = (await history.GetMembersAsync(added.Select(row => row.TransferId).ToArray(), cancellationToken)
                    .ConfigureAwait(false)).ToDictionary(row => row.Id);
                foreach (var row in added) totals.Apply(row, stored.GetValueOrDefault(row.TransferId));
            }
            totals.Coverage = coverage;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error);
            if (groupReadWarnings.TryAcquire(out long suppressed))
                ServerLogMessages.TransferScopeTotalsReadFailed(logger ?? NullLogger<TransferReadService>.Instance,
                    ex, activity?.TraceId.ToString() ?? Guid.NewGuid().ToString("N"), totals.Direction,
                    (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, suppressed);
            // Unavailable totals differ from any coverage read later, so the next flush counts again.
            totals.Coverage = new(TransferCoverageState.Unavailable, "Transfer totals could not be read.");
        }
        return Publish();

        TransferScopeTotalsDto? Publish()
        {
            var next = totals.ToDto();
            if (next == totals.Published) return null;
            return totals.Published = next;
        }
    }

    /// <summary>Folder totals; with a text filter, of the members it keeps, without retry status.</summary>
    public async Task<TransferGroupSummariesResponseDto> GetTransferGroupSummariesAsync(
        IReadOnlyList<TransferGroupKeyDto> groups,
        CancellationToken cancellationToken = default,
        string? filterText = null)
    {
        ArgumentNullException.ThrowIfNull(groups);
        filterText = TransferTextFilter.Normalize(filterText);
        var readPosition = live.GetTransferReadPosition();
        var coverage = RetainedTransferCoverage();
        if (coverage.State == TransferCoverageState.Unavailable
            || persistence.TransferHistory is null)
            return new([], coverage, readPosition);

        var requested = groups.Select(group => new TransferGroupKey(
                group.Direction.ToString(), group.Username, group.GroupRef))
            .ToHashSet();
        if (requested.Count == 0)
            return new([], coverage, readPosition);

        // Capture volatile rows before their durable successors. The reader
        // obtains group totals and overlap rows from one SQLite snapshot.
        var current = live.GetTransferGroupSnapshot(groups.ToHashSet())
            .Where(row => row.MatchesText(filterText)).ToArray();
        PersistedTransferGroupProjection retained = await persistence.TransferHistory
            .GetGroupProjectionAsync(requested, current.Select(row => row.TransferId).ToArray(), cancellationToken, filterText)
            .ConfigureAwait(false);
        var totals = retained.Summaries.ToDictionary(summary => summary.Key);
        var persistedById = retained.OverlappingTransfers.ToDictionary(transfer => transfer.Id);

        foreach (TransferReadSnapshot liveRow in current)
        {
            persistedById.TryGetValue(liveRow.TransferId, out TransferGroupMember? persisted);
            if (persisted is { RemovedAtUtc: null })
                AdjustGroupTotals(totals, persisted, -1);
            var chosen = TransferReadModel.ForGroup(liveRow, persisted);
            if (chosen.RemovedAtUtc is null)
                AdjustGroupTotals(totals, chosen, 1);
        }

        var folderKeys = totals.Values.Where(s => filterText is null && s.Key.Direction == "Download" && s.Key.Username != null
                && s.QueuedCount + s.InProgressCount == 0 && s.FailedCount + s.CancelledCount + s.InterruptedCount > 0)
            .Where(s => Guid.TryParse(s.Key.GroupRef, out _))
            .ToDictionary(s => s.Key, s => new DirectoryRetryKey(Guid.Parse(s.Key.GroupRef), s.Key.Username));
        var retries = persistence.JobHistory == null || folderKeys.Count == 0 ? []
            : await persistence.JobHistory.GetDirectoryRetryStatusAsync(folderKeys.Values, cancellationToken);
        FolderRetryStatusDto? Retry(TransferGroupKey key) => folderKeys.TryGetValue(key, out var folder)
            && retries.TryGetValue(folder, out var status) ? new(status.MissingFiles, status.CompletedOnRetry) : null;

        return new(totals.Values
            .Where(summary => summary.FileCount > 0 && requested.Contains(summary.Key))
            .Select(summary => new TransferGroupSummaryDto(
                    new TransferGroupKeyDto(
                        Enum.Parse<TransferCommandDirection>(summary.Key.Direction, ignoreCase: true),
                        summary.Key.Username,
                        summary.Key.GroupRef),
                    summary.FileCount,
                    summary.KnownTotalBytes,
                    summary.TransferredBytes,
                    summary.SpeedBytesPerSecond,
                    summary.UnknownTotalCount,
                    summary.KnownRemainingActiveBytes,
                    summary.UnknownActiveTotalCount,
                    summary.QueuedCount,
                    summary.InProgressCount,
                    summary.SucceededCount,
                    summary.FailedCount,
                    summary.CancelledCount,
                    summary.InterruptedCount, Retry(summary.Key)))
            .OrderBy(summary => summary.Key.Direction)
            .ThenBy(summary => summary.Key.Username, StringComparer.Ordinal)
            .ThenBy(summary => summary.Key.GroupRef, StringComparer.Ordinal)
            .ToArray(), coverage, readPosition);
    }

    private static void AdjustGroupTotals(
        Dictionary<TransferGroupKey, PersistedTransferGroupSummary> totals,
        TransferGroupMember row,
        int sign)
    {
        if (row.GroupRef is null) return;
        var key = new TransferGroupKey(row.Direction, row.Username, row.GroupRef);
        totals.TryGetValue(key, out PersistedTransferGroupSummary? current);
        current ??= new(key, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        long? size = row.TotalBytes ?? row.FileSize;
        bool active = string.Equals(row.TerminalOutcome, "None", StringComparison.OrdinalIgnoreCase);
        bool queued = active && TransferReadModel.IsQueued(row.State);
        totals[key] = current with
        {
            FileCount = current.FileCount + sign,
            KnownTotalBytes = current.KnownTotalBytes + sign * (size ?? 0),
            TransferredBytes = current.TransferredBytes + sign * row.TransferredBytes,
            SpeedBytesPerSecond = current.SpeedBytesPerSecond
                + (active ? sign * (row.BytesPerSecond ?? 0) : 0),
            UnknownTotalCount = current.UnknownTotalCount + (size is null ? sign : 0),
            KnownRemainingActiveBytes = current.KnownRemainingActiveBytes
                + (active && size is not null ? sign * Math.Max(0, size.Value - row.TransferredBytes) : 0),
            UnknownActiveTotalCount = current.UnknownActiveTotalCount + (active && size is null ? sign : 0),
            QueuedCount = current.QueuedCount + (queued ? sign : 0),
            InProgressCount = current.InProgressCount + (active && !queued ? sign : 0),
            SucceededCount = current.SucceededCount + (row.TerminalOutcome == "Succeeded" ? sign : 0),
            FailedCount = current.FailedCount + (row.TerminalOutcome == "Failed" ? sign : 0),
            CancelledCount = current.CancelledCount + (row.TerminalOutcome == "Cancelled" ? sign : 0),
            InterruptedCount = current.InterruptedCount + (row.TerminalOutcome == "Interrupted" ? sign : 0),
        };
    }

    internal static TransferTimelinePageDto ComposeTransferTimeline(
        IReadOnlyList<TransferStateDto> retained,
        IReadOnlyList<TransferStateDto> liveRows,
        IReadOnlyList<TransferStateDto> queuedRows,
        int limit,
        bool retainedHasMore,
        bool queueHasMore,
        TransferRetainedCoverageDto retainedCoverage)
    {
        var candidates = retained.ToDictionary(item => item.TransferId);
        foreach (TransferStateDto row in liveRows)
            candidates[row.TransferId] = candidates.TryGetValue(row.TransferId, out TransferStateDto? retainedRow)
                ? TransferReadModel.Merge(retainedRow, row)
                : row;
        foreach (TransferStateDto row in queuedRows)
            candidates[row.TransferId] = candidates.TryGetValue(row.TransferId, out TransferStateDto? queuedRetainedRow)
                ? TransferReadModel.Merge(queuedRetainedRow, row)
                : row;

        var ordered = candidates.Values
            .OrderByDescending(item => item.CreatedAtUtc)
            .ThenByDescending(item => item.TransferId)
            .ToList();
        bool hasMore = ordered.Count > limit
            || retainedHasMore
            || queueHasMore;
        if (ordered.Count > limit)
            ordered.RemoveRange(limit, ordered.Count - limit);
        string? next = hasMore && ordered.Count > 0
            ? TransferHistoryReader.EncodeCursor(
                ordered[^1].CreatedAtUtc.ToUnixTimeMilliseconds(),
                ordered[^1].TransferId)
            : null;
        return new TransferTimelinePageDto(ordered, next, retainedCoverage);
    }

    public async Task<TransferCommandReceiptDto> RemoveTransfersAsync(
        TransferRemovalFilter filter,
        CancellationToken cancellationToken = default)
    {
        if (persistence.TransferHistory is null)
            throw new NotSupportedException(
                "Transfer removal is unavailable because persistence is disabled or not started.");
        filter = filter with { FilterText = TransferTextFilter.Normalize(filter.FilterText) };
        // A terminal delta is readable before its durable successor exists.
        // Remove only after those known terminal writes can participate, then
        // release the same captured population rather than newer completions.
        var terminal = live.GetActiveTransferSnapshot()
            .Where(transfer => transfer.Status.IsTerminal && MatchesRemovalFilter(transfer, filter)).ToArray();
        foreach (var transfer in terminal)
            await persistence.WaitForTransferHandoffAsync(
                transfer.TransferId, transfer.Revision, cancellationToken).ConfigureAwait(false);
        TransferRemovalResult result = await persistence.TransferHistory
            .RemoveAsync(filter, cancellationToken)
            .ConfigureAwait(false);

        foreach (var transfer in terminal)
            live.RemoveTerminalTransfer(transfer.TransferId);

        if (result.ChangedCount > 0)
            live.MarkTransferHistoryChanged();

        return new TransferCommandReceiptDto(
            result.ResolvedCount,
            result.ChangedCount,
            result.NoOpCount,
            result.RejectedCount,
            FailedCount: 0,
            result.Reasons.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new ReasonCountDto(pair.Key, pair.Value))
                .ToArray());
    }

    private static bool MatchesRemovalFilter(
        TransferStateDto transfer,
        TransferRemovalFilter filter)
    {
        DateTimeOffset created = transfer.Scheduling?.RequestedAtUtc
            ?? DateTimeOffset.UnixEpoch;
        return (!filter.TransferId.HasValue || transfer.TransferId == filter.TransferId.Value)
            && (filter.Direction is null || EqualsFilter(transfer.Identity.Direction, filter.Direction))
            && (filter.TerminalOutcome is null
                || EqualsFilter(transfer.Status.TerminalOutcome.ToString(), filter.TerminalOutcome))
            && (filter.Username is null
                || string.Equals(transfer.Identity.Username, filter.Username, StringComparison.Ordinal))
            && (filter.GroupRef is null
                || string.Equals(transfer.Identity.GroupRef, filter.GroupRef, StringComparison.Ordinal))
            && TransferReadModel.MatchesText(transfer, filter.FilterText)
            && (!filter.FromUtc.HasValue || created >= filter.FromUtc.Value)
            && (!filter.ToUtc.HasValue || created <= filter.ToUtc.Value);
    }

    private TransferRetainedCoverageDto RetainedTransferCoverage()
    {
        if (!persistence.IsEnabled)
            return new(TransferCoverageState.Unavailable, "PersistenceDisabled");
        if (!persistence.IsStarted || persistence.TransferHistory == null)
            return new(TransferCoverageState.Unavailable, "PersistenceUnavailable");
        return persistence.HealthSnapshot?.State switch
        {
            PersistenceHealthState.Degraded => new(
                TransferCoverageState.Degraded,
                "PersistenceDegraded"),
            PersistenceHealthState.Unhealthy => new(
                TransferCoverageState.Unavailable,
                "PersistenceUnhealthy"),
            _ => new(TransferCoverageState.Available),
        };
    }

    private static bool CanIncludeQueuedUploads(TransferQuery query)
        => (query.Direction == null || EqualsFilter(query.Direction, "Upload"))
            && (query.Source == null || EqualsFilter(query.Source, "SoulseekPeer"))
            && (query.State == null || EqualsFilter(query.State, "Queued") || EqualsFilter(query.State, "QueuedLocally"))
            && (query.TerminalOutcome == null || EqualsFilter(query.TerminalOutcome, "None"));

    private static bool MatchesTransferFilter(
        TransferReadSnapshot row, TransferQuery query,
        TransferHistoryReader.TransferCursorValue? boundary = null)
    {
        long created = row.RequestedAtUtc?.ToUnixTimeMilliseconds() ?? 0;
        if (boundary is { } cursor
            && (created > cursor.CreatedAtUtc
                || created == cursor.CreatedAtUtc
                && row.TransferId.CompareTo(cursor.Id) >= 0))
            return false;
        return (!query.JobId.HasValue || row.JobId == query.JobId)
            && (!query.WorkflowId.HasValue || row.WorkflowId == query.WorkflowId)
            && (query.Direction == null || EqualsFilter(row.Direction, query.Direction))
            && (query.Source == null || EqualsFilter(row.Source, query.Source))
            && (query.State == null || EqualsFilter(row.State, query.State)
                || EqualsFilter(query.State, "Queued") && TransferReadModel.IsQueued(row.State))
            && (query.TerminalOutcome == null || EqualsFilter(row.TerminalOutcome.ToString(), query.TerminalOutcome))
            && (query.Username == null || string.Equals(row.Username, query.Username, StringComparison.Ordinal))
            && (query.GroupRef == null || string.Equals(row.GroupRef, query.GroupRef, StringComparison.Ordinal))
            && row.MatchesText(query.FilterText)
            && (!query.FromUtc.HasValue || created >= query.FromUtc.Value.ToUnixTimeMilliseconds())
            && (!query.ToUtc.HasValue || created <= query.ToUtc.Value.ToUnixTimeMilliseconds());
    }

    private static bool EqualsFilter(string left, string right)
        => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private async Task<(TransferStateDto Transfer, TransferAttemptHistoryDto? LatestAttempt)?> GetHistoricalTransferAsync(
        Guid transferId,
        CancellationToken cancellationToken = default)
    {
        if (persistence.TransferHistory == null)
            return null;
        var detail = await persistence.TransferHistory.GetTransferAsync(transferId, cancellationToken).ConfigureAwait(false);
        return detail == null
            ? null
            : (TransferReadModel.FromRetained(detail.Transfer), detail.LatestAttempt == null ? null : ToAttempt(detail.LatestAttempt));
    }

    public async Task<TransferDetailDto?> GetTransferDetailAsync(
        Guid transferId,
        CancellationToken cancellationToken = default)
    {
        LiveTransferDetail? liveDetail = live.GetLiveTransferDetail(transferId);
        var historical = await GetHistoricalTransferAsync(
            transferId,
            cancellationToken).ConfigureAwait(false);
        if (liveDetail is null && historical is null)
            return null;

        TransferQueueEstimateDto? estimate = null;
        if (liveDetail is not null
            && liveDetail.Transfer.Status.Phase == TransferPhase.QueuedLocally
            && runtime?.Sharing is { } sharing)
        {
            var value = sharing.Uploads.GetQueueEstimate(transferId);
            estimate = new TransferQueueEstimateDto(
                value.AheadCount,
                value.QueueRevision);
        }

        var transfer = historical is { } retained
            ? liveDetail is { } current
                ? TransferReadModel.Merge(retained.Transfer, current.Transfer)
                : retained.Transfer
            : liveDetail!.Transfer;
        var latestAttempt = liveDetail?.LatestAttempt;
        if (historical?.LatestAttempt is { } storedAttempt
            && (latestAttempt is null || storedAttempt.AttemptNumber > latestAttempt.AttemptNumber
                || storedAttempt.AttemptNumber == latestAttempt.AttemptNumber && storedAttempt.Revision > latestAttempt.Revision))
            latestAttempt = storedAttempt;
        return new TransferDetailDto(transfer, estimate, latestAttempt);
    }

    public async Task<CombinedTransferAttemptPage?> GetTransferAttemptsAsync(
        Guid transferId,
        int afterAttemptNumber,
        int limit,
        CancellationToken cancellationToken = default)
    {
        // Capture live attempts before reading their durable successors, so a
        // transfer cannot disappear between retirement and the SQLite snapshot.
        // Never wait for the writer just to read an already-visible transfer.
        var current = live.GetLiveTransferAttempts(
            transferId, afterAttemptNumber, limit == int.MaxValue ? limit : limit + 1);
        var retained = persistence.TransferHistory == null ? null
            : await persistence.TransferHistory.GetAttemptsAsync(
                transferId, afterAttemptNumber, limit, cancellationToken).ConfigureAwait(false);
        if (current == null && retained == null)
            return null;
        var attempts = (current ?? []).ToDictionary(attempt => attempt.AttemptNumber);
        foreach (var item in retained?.Items ?? [])
        {
            var attempt = ToAttempt(item);
            if (!attempts.TryGetValue(attempt.AttemptNumber, out var previous)
                || previous.Revision < attempt.Revision)
                attempts[attempt.AttemptNumber] = attempt;
        }
        var ordered = attempts.Values.OrderBy(attempt => attempt.AttemptNumber).ToList();
        bool hasMore = ordered.Count > limit || retained?.NextAttemptNumber != null;
        if (ordered.Count > limit)
            ordered.RemoveRange(limit, ordered.Count - limit);
        return new CombinedTransferAttemptPage(ordered,
            hasMore && ordered.Count > 0 ? ordered[^1].AttemptNumber : null);
    }

    private static TransferAttemptHistoryDto ToAttempt(PersistedTransferAttempt attempt)
        => new(
            attempt.Id, attempt.TransferId, attempt.AttemptNumber, attempt.Source, attempt.State,
            attempt.SourceUsername, attempt.SourcePath, attempt.OutputPath,
            attempt.StartedAtUtc, attempt.CompletedAtUtc,
            Enum.TryParse<TransferFailureReason>(attempt.FailureReason, out var reason) ? reason : TransferFailureReason.Unknown,
            attempt.FailureMessage, attempt.Revision, Enum.Parse<TransferCancellationSource>(attempt.CancellationSource));

}
