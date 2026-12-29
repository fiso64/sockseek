using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Sockseek.Api;
using Sockseek.Server.Authentication;
using Sockseek.Server.Persistence;

namespace Sockseek.Server;

internal static class TransferEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/transfers", async (
            TransferReadService transfers,
            Guid? jobId,
            Guid? workflowId,
            TransferDirection? direction,
            [FromQuery] TransferPhase[]? phase,
            TransferTerminalOutcome? terminalOutcome,
            string? username,
            string? groupRef,
            string? filterText,
            bool? includeRemoved,
            string? cursor,
            int? limit,
            ClaimsPrincipal user,
            CancellationToken cancellationToken) =>
        {
            if (jobId is null && !ApiKeyScopes.Has(user, ApiKeyScope.Downloads))
                return ApiKeyScopes.Refuse("This API key can only list the transfers of one job, by jobId.");
            var page = await transfers.GetTransfersAsync(new(
                Cursor: cursor, Limit: limit ?? ServerProtocol.DefaultPageSize,
                JobId: jobId, WorkflowId: workflowId, Direction: direction, Phases: phase, TerminalOutcome: terminalOutcome, Username: username,
                IncludeRemoved: includeRemoved ?? false, GroupRef: groupRef, FilterText: filterText),
                cancellationToken);
            return Results.Ok(page);
        })
            .WithName("listTransfers")
            .ForKeys(ApiKeyScope.Manual)
            .WithTags("Transfers")
            .WithSummary("Pages the combined newest-first live and retained transfer timeline.")
            .WithDescription("The cursor is a moving keyset over stable creation time and transfer ID. New transfers may appear above an existing traversal; status changes do not reorder rows.")
            .Produces<TransferTimelinePageDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest);

        app.MapGet("/api/transfers/analytics", async (
            string? range,
            TransferAnalyticsFacade analytics,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await analytics.GetAsync(range, cancellationToken));
        })
            .WithName("getTransferAnalytics")
            .WithTags("Transfers")
            .WithSummary("Gets bounded transfer analytics for a range.")
            .WithDescription("Ranges are 24h, 7d, 30d, 90d, 1y, or all. Coverage explicitly reports retention and persistence degradation; byte activity is cumulative-attempt accounting, not transfer creation size.")
            .Produces<TransferAnalyticsDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest);

        app.MapPost("/api/transfers/timeline", async (
            TransferTimelineScopeDto scope,
            TransferReadService transfers,
            ServerEventBroadcaster events,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await transfers.GetTransferTimelineSnapshotAsync(scope, events, cancellationToken));
        })
            .WithName("getTransferTimelineSnapshot")
            .WithTags("Transfers")
            .WithSummary("Snapshots a timeline extent, expanded files and requested folder totals.")
            .WithDescription("Uses the same scoped read as ObserveTransferTimeline. Window membership and boundary describe the moving prefix independently of explicitly requested additional files.")
            .Produces<TransferTimelineUpdateDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest);

        app.MapGet("/api/transfers/{transferId:guid}", async (
            Guid transferId,
            TransferReadService transfers,
            CancellationToken cancellationToken) =>
        {
            var detail = await transfers.GetTransferDetailAsync(transferId, cancellationToken);
            return detail != null
                ? Results.Ok(detail)
                : Results.NotFound(new ApiErrorDto(
                    "The transfer was not found.",
                    ApiErrorCodes.TransferNotFound));
        })
            .WithName("getTransfer")
            .WithTags("Transfers")
            .WithSummary("Gets one transfer with its latest attempt and optional queue estimate.")
            .Produces<TransferDetailDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound);

        app.MapPost("/api/transfers/{transferId:guid}/cancel", async (
            Guid transferId,
            EngineSupervisor supervisor,
            TransferReadService transfers,
            CancellationToken cancellationToken) =>
        {
            TransferStateDto? live = supervisor.StateStore.GetLiveTransfer(transferId);
            if (live?.Identity.Direction == TransferDirection.Download)
            {
                if (!supervisor.TryCancelDownloadTransfer(transferId))
                {
                    return Results.Conflict(new ApiErrorDto(
                        "The download transfer is no longer cancellable.",
                        ApiErrorCodes.TransferNotCancellable));
                }
                return Results.Ok(supervisor.StateStore.GetLiveTransfer(transferId) ?? live);
            }

            SharingRuntime? sharing = supervisor.Runtime.Sharing;
            if (sharing is null)
            {
                return Results.Json(
                    new ApiErrorDto("Transfer runtime is unavailable.", ApiErrorCodes.TransfersUnavailable),
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            var current = sharing.Uploads.GetTransfer(transferId);
            if (current is null)
            {
                TransferDetailDto? retained = await transfers.GetTransferDetailAsync(
                    transferId,
                    cancellationToken);
                return retained is null
                    ? Results.NotFound(new ApiErrorDto(
                        "The transfer was not found.",
                        ApiErrorCodes.TransferNotFound))
                    : Results.Conflict(new ApiErrorDto(
                        "The retained transfer is no longer cancellable.",
                        ApiErrorCodes.TransferNotCancellable));
            }
            if (!sharing.Uploads.Cancel(transferId))
            {
                return Results.Conflict(
                    new ApiErrorDto("The transfer is no longer cancellable.", ApiErrorCodes.TransferNotCancellable));
            }
            return Results.Ok(supervisor.StateStore.GetLiveTransfer(transferId));
        })
            .WithName("cancelTransfer")
            .WithTags("Transfers")
            .WithSummary("Cancels a queued or active download or upload transfer.")
            .WithDescription("Cancelling a download cancels the job of that file, and no other source is tried. An album or folder goes on with its other files.")
            .Produces<TransferStateDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status409Conflict)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapPost("/api/transfers/{transferId:guid}/retry", async (Guid transferId,
            EngineSupervisor supervisor, CancellationToken ct) =>
        {
            try
            {
                var job = await supervisor.Submissions.RetryDownloadAsync(transferId, ct);
                return job == null
                    ? Results.NotFound(new ApiErrorDto($"Transfer '{transferId}' was not found.", ApiErrorCodes.TransferNotFound))
                    : Results.Accepted($"/api/jobs/{job.JobId}", job);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new ApiErrorDto(ex.Message, ApiErrorCodes.TransferNotRetryable));
            }
        }).WithName("retryTransfer").WithTags("Transfers").WithSummary("Retry one failed or interrupted download from its original peer.")
            .WithDescription("Answers with the job that downloads the file. For a file of an album or folder, that job covers the whole folder. Use listTransfers for the file's own outcome.")
            .Produces<JobSummaryDto>(StatusCodes.Status202Accepted).Produces(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status409Conflict)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapPost("/api/transfers/cancel", (
            BulkCancelTransfersRequestDto request,
            EngineSupervisor supervisor) =>
            Results.Ok(supervisor.CancelTransfers(request)))
            .WithName("cancelTransfers")
            .WithTags("Transfers")
            .WithSummary("Cancels a snapshot of transfers by direction, queue state, and optional exact peer/group.")
            .WithDescription("All also cancels the albums and folders whose downloads it covers, including their files still waiting for a transfer slot. Other scopes cancel a snapshot of matching transfers.")
            .Produces<TransferCommandReceiptDto>();

        app.MapDelete("/api/transfers/{transferId:guid}", async (
            Guid transferId,
            TransferReadService transfers,
            CancellationToken cancellationToken) =>
        {
            var receipt = await transfers.RemoveTransfersAsync(new(TransferId: transferId), cancellationToken);
            return receipt switch
            {
                { RejectedCount: 0 } => Results.NoContent(),
                { ResolvedCount: 0 } => Results.NotFound(new ApiErrorDto("The transfer was not found.", ApiErrorCodes.TransferNotFound)),
                _ => Results.Conflict(new ApiErrorDto("The transfer has not ended.", ApiErrorCodes.TransferNotFinished)),
            };
        })
            .WithName("removeTransfer")
            .WithTags("Transfers")
            .WithSummary("Removes one terminal retained transfer.")
            .WithDescription("Removal hides a terminal transfer from ordinary listings while preserving history and statistics. A transfer that has not ended answers 409.")
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status503ServiceUnavailable);

        app.MapPost("/api/transfers/remove", async (
            RemoveTransfersRequestDto request,
            TransferReadService transfers,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await transfers.RemoveTransfersAsync(
                new Sockseek.Persistence.Read.TransferRemovalFilter(
                    Direction: request.Direction,
                    TerminalOutcome: request.TerminalOutcome,
                    Username: request.Username,
                    FromUtc: request.FromUtc,
                    ToUtc: request.ToUtc,
                    GroupRef: request.GroupRef,
                    FilterText: request.FilterText),
                cancellationToken));
        })
            .WithName("removeTransfers")
            .WithTags("Transfers")
            .WithSummary("Removes terminal transfers from listings, optionally scoped to an exact peer/group.")
            .WithDescription("Preserves retained history and statistics, excludes active transfers, and returns bounded outcome counts.")
            .Produces<TransferCommandReceiptDto>()
            .Produces(StatusCodes.Status503ServiceUnavailable);

        app.MapGet("/api/transfers/{transferId:guid}/attempts", async (
            Guid transferId,
            int? cursor,
            int? limit,
            TransferReadService transfers,
            CancellationToken cancellationToken) =>
        {
            var page = await transfers.GetTransferAttemptsAsync(
                transferId, cursor ?? 0, limit ?? ServerProtocol.DefaultPageSize, cancellationToken);
            return page != null
                ? Results.Ok(new PageDto<TransferAttemptHistoryDto>(page.Items,
                    page.NextAttemptNumber?.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                : Results.NotFound();
        })
            .WithName("listTransferAttempts")
            .WithTags("Transfers")
            .WithSummary("Lists current and retained attempts for one transfer.")
            .Produces<PageDto<TransferAttemptHistoryDto>>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound);
    }
}
