using Sockseek.Api;
using Sockseek.Server.Authentication;
using Sockseek.Server.Persistence;

namespace Sockseek.Server.Planning;

internal static class SearchViewEndpoints
{
    // Nullable query parameters keep generated request delegates on standard
    // Func signatures; each handler applies its collection's default below.
    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapPost("/api/jobs/{jobId:guid}/search-views", CreateViewAsync)
            .WithName("openSearchView")
            .ForKeys(ApiKeyScope.Manual)
            .MapErrors(Failure)
            .WithTags("Search Views")
            .WithSummary("Opens a view of a search's results.")
            .WithDescription("kind chooses how results are arranged: Files is every file as a flat list, the directory and group kinds arrange them by folder or by track and album. Left out, the view opens the way the web UI shows this search. The view starts empty and fills as the search runs; page reads return its latest revision unless one is named, and each page says whether that revision is complete.")
            .Produces<SearchViewSummaryDto>(StatusCodes.Status202Accepted)
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapGet("/api/search-views/{viewId:guid}", Get)
            .WithName("getSearchView")
            .ForKeys(ApiKeyScope.Manual)
            .MapErrors(Failure)
            .WithTags("Search Views")
            .WithSummary("Gets fixed-size counters and the latest immutable revision.")
            .Produces<SearchViewSummaryDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapDelete("/api/search-views/{viewId:guid}", (Guid viewId, SearchViewCoordinator coordinator) =>
            {
                coordinator.Release(viewId);
                return Results.NoContent();
            })
            .WithName("releaseSearchView")
            .ForKeys(ApiKeyScope.Manual)
            .WithTags("Search Views")
            .WithSummary("Releases a view its client no longer reads, such as one a refinement replaced.")
            .WithDescription("Views otherwise stay available until they expire. Releasing an unknown or expired view succeeds.")
            .Produces(StatusCodes.Status204NoContent);

        app.MapGet("/api/search-views/{viewId:guid}/revisions/{revision:long}/lifetime",
            (Guid viewId, long revision, SearchViewCoordinator coordinator, HttpResponse response) =>
            {
                response.Headers.CacheControl = "no-store";
                var remaining = coordinator.Cache.RemainingLifetime(viewId, revision);
                return remaining is { } time
                    ? Results.Ok(new SearchViewRevisionLifetimeDto((long)Math.Ceiling(time.TotalMilliseconds)))
                    : NotFound();
            })
            .WithName("getSearchViewRevisionLifetime")
            .WithTags("Search Views")
            .WithSummary("Checks how long a result revision remains available without extending its lifetime.")
            .Produces<SearchViewRevisionLifetimeDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound);

        app.MapGet("/api/search-views/{viewId:guid}/definition", GetDefinition)
            .WithName("getSearchViewDefinition")
            .MapErrors(Failure)
            .WithTags("Search Views")
            .WithSummary("Gets the exact projection and effective search settings retained for this view.")
            .Produces<SearchViewDefinitionDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapGet("/api/search-views/{viewId:guid}/files", GetFiles)
            .WithName("listSearchViewFiles")
            .ForKeys(ApiKeyScope.Manual)
            .MapErrors(Failure)
            .WithTags("Search Views")
            .WithSummary("Pages file rows from one immutable search-view revision.")
            .WithDescription("sortOrder reorders the existing projected rows; omitting it uses the view default. Keep the same sortOrder value (or omission) when continuing a cursor. Cursors bind the view, revision and requested order; counters describe the same revision as the rows.")
            .Produces<SearchViewPageDto<SearchViewFileDto>>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapGet("/api/search-views/{viewId:guid}/directories", GetDirectories)
            .WithName("listSearchViewDirectories")
            .ForKeys(ApiKeyScope.Manual)
            .MapErrors(Failure)
            .WithTags("Search Views")
            .WithSummary("Pages exact peer-directory summaries from one immutable revision.")
            .WithDescription("sortOrder reorders existing directory summaries; omitting it uses the view default. Keep the same sortOrder and firstWithFile values (or omissions) when continuing a cursor. Membership, counters and child-file ordering retain their revision semantics.")
            .Produces<SearchViewPageDto<SearchViewDirectoryDto>>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapGet(
                "/api/search-views/{viewId:guid}/directories/{directoryRef}/files",
                GetDirectoryFiles)
            .WithName("listSearchViewDirectoryFiles")
            .ForKeys(ApiKeyScope.Manual)
            .MapErrors(Failure)
            .WithTags("Search Views")
            .WithSummary("Pages exact relative child paths under a directory in one immutable revision.")
            .Produces<SearchViewDirectoryFilePageDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapPost(
                "/api/search-views/{viewId:guid}/directories/retrieve",
                RetrieveDirectoryAsync)
            .WithName("retrieveSearchViewDirectory")
            .ForKeys(ApiKeyScope.Manual)
            .MapErrors(Failure)
            .WithTags("Search Views")
            .WithSummary("Retrieves an exact peer directory issued by a Search View revision.")
            .WithDescription("Runs the generic folder-retrieval job. Completion publishes retrieved totals and child refs as a new immutable Search View revision; the issuing revision remains unchanged.")
            .Produces<JobSummaryDto>(StatusCodes.Status202Accepted)
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapGet("/api/search-views/{viewId:guid}/track-groups", GetTrackGroups)
            .WithName("listSearchViewTrackGroups")
            .ForKeys(ApiKeyScope.Manual)
            .MapErrors(Failure)
            .WithTags("Search Views")
            .WithSummary("Pages track group summaries from one immutable revision.")
            .Produces<SearchViewPageDto<SearchViewTrackGroupDto>>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapGet(
                "/api/search-views/{viewId:guid}/track-groups/{groupRef}/options",
                GetTrackGroupOptions)
            .WithName("listSearchViewTrackGroupOptions")
            .ForKeys(ApiKeyScope.Manual)
            .MapErrors(Failure)
            .WithTags("Search Views")
            .WithSummary("Pages one track group's ordered options.")
            .WithDescription("Filter by peer or path, or use previousTo or nextTo with an exact option ref to read one unfiltered neighbor and its one-based position.")
            .Produces<SearchViewTrackGroupOptionPageDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapGet("/api/search-views/{viewId:guid}/album-groups", GetAlbumGroups)
            .WithName("listSearchViewAlbumGroups")
            .ForKeys(ApiKeyScope.Manual)
            .MapErrors(Failure)
            .WithTags("Search Views")
            .WithSummary("Pages album group summaries from one immutable revision.")
            .Produces<SearchViewPageDto<SearchViewAlbumGroupDto>>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapGet(
                "/api/search-views/{viewId:guid}/album-groups/{groupRef}/options",
                GetAlbumGroupOptions)
            .WithName("listSearchViewAlbumGroupOptions")
            .ForKeys(ApiKeyScope.Manual)
            .MapErrors(Failure)
            .WithTags("Search Views")
            .WithSummary("Pages one album group's directory options.")
            .WithDescription("Filter by peer or path, or use previousTo or nextTo with an exact option ref to read one unfiltered neighbor and its one-based position.")
            .Produces<SearchViewAlbumGroupOptionPageDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapPost("/api/search-views/{viewId:guid}/chosen-options/resolve", ResolveChosenOptions)
            .WithName("resolveSearchViewChosenOptions")
            .MapErrors(Failure)
            .WithTags("Search Views")
            .WithSummary("Reads exact browser-held group choices in one Search View revision.")
            .WithDescription("Returns a current option DTO or an explicit miss for each requested group. Choices remain client-owned and are never saved by this read.")
            .Produces<ResolveSearchViewChosenOptionsResponseDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapGet("/api/search-views/{viewId:guid}/updates", GetUpdatesAsync)
            .WithName("getSearchViewUpdates")
            .ForKeys(ApiKeyScope.Manual)
            .MapErrors(Failure)
            .WithTags("Search Views")
            .WithSummary("Gets the latest fixed-size summary for inexpensive live refresh.")
            .WithDescription("When HasNewRevision is true, refetch only visible pages and expanded groups at Summary.Revision. Optional waitForChange waits up to one second for a new revision; completed Views return immediately.")
            .Produces<SearchViewUpdateDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapPost("/api/search-views/{viewId:guid}/commit", CommitSelectionAsync)
            .WithName("commitSearchView")
            .MapErrors(Failure)
            .WithTags("Search Views")
            .WithSummary("Commits a client-owned revision-bound selection as one submission.")
            .WithDescription("The fixed-size receipt reports independent resolution outcomes; runtime jobs are traversed through the jobs API.")
            .Produces<CommitSearchViewSelectionResponseDto>(StatusCodes.Status202Accepted)
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapPost("/api/search-views/{viewId:guid}/downloaded-groups", DownloadedGroups)
            .WithName("findSearchViewDownloadedGroups")
            .MapErrors(Failure)
            .WithTags("Search Views")
            .WithSummary("Returns the song or album group references that were downloaded before.")
            .Produces<string[]>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status409Conflict)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapPost("/api/search-views/{viewId:guid}/selection-settings", ResolveSelectionSettings)
            .WithName("resolveSearchViewSelectionSettings")
            .MapErrors(Failure)
            .WithTags("Search Views")
            .WithSummary("Resolves the effective download defaults for a client-owned selection.")
            .Produces<ResolveSearchViewSelectionSettingsResponseDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapPost("/api/search-views/{viewId:guid}/selection-counts", CountSelection)
            .WithName("countSearchViewSelection")
            .MapErrors(Failure)
            .WithTags("Search Views")
            .WithSummary("Counts observed public and locked files in a client-owned selection.")
            .Produces<CountSearchViewSelectionResponseDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<IResult> CreateViewAsync(
        Guid jobId,
        CreateSearchViewRequestDto request,
        SearchViewCoordinator coordinator,
        CancellationToken cancellationToken)
    {
        SearchViewSummaryDto? created = await coordinator.CreateAsync(
            jobId,
            request,
            cancellationToken).ConfigureAwait(false);
        return created == null
            ? Results.NotFound(new ApiErrorDto("The search job was not found.", ApiErrorCodes.NotFound))
            : Results.Accepted($"/api/search-views/{created.ViewId}", created);
    }

    private static async Task<IResult> CommitSelectionAsync(
        Guid viewId,
        CommitSearchViewSelectionRequestDto request,
        SearchViewCoordinator coordinator,
        CancellationToken cancellationToken)
    {
        CommitSearchViewSelectionResponseDto? receipt = await coordinator.Selections
            .CommitSelectionAsync(viewId, request, cancellationToken)
            .ConfigureAwait(false);
        return receipt == null
            ? NotFound()
            : Results.Accepted($"/api/submissions/{receipt.SubmissionId}", receipt);
    }

    private static async Task<IResult> DownloadedGroups(Guid viewId, SearchViewDownloadedGroupsRequestDto request,
        SearchViewCoordinator coordinator, CancellationToken cancellationToken)
    {
        var groups = await coordinator.Selections.DownloadedGroupsAsync(viewId, request, cancellationToken);
        return groups == null ? NotFound() : Results.Ok(groups);
    }

    private static async Task<IResult> ResolveSelectionSettings(
        Guid viewId,
        ResolveSearchViewSelectionSettingsRequestDto request,
        SearchViewCoordinator coordinator,
        CancellationToken cancellationToken)
    {
        var settings = coordinator.Selections.ResolveSelectionSettings(viewId, request, cancellationToken);
        return settings == null ? NotFound() : Results.Ok(settings);
    }

    private static async Task<IResult> CountSelection(
        Guid viewId,
        CountSearchViewSelectionRequestDto request,
        SearchViewCoordinator coordinator,
        CancellationToken cancellationToken)
    {
        var counts = coordinator.Selections.CountSelection(viewId, request, cancellationToken);
        return counts == null ? NotFound() : Results.Ok(counts);
    }

    private static async Task<IResult> ResolveChosenOptions(
        Guid viewId,
        ResolveSearchViewChosenOptionsRequestDto request,
        SearchViewCoordinator coordinator,
        CancellationToken cancellationToken)
    {
        var resolved = coordinator.ResolveChosenOptions(viewId, request, cancellationToken);
        return resolved == null ? NotFound() : Results.Ok(resolved);
    }

    private static async Task<IResult> GetDirectories(
        Guid viewId,
        long? revision,
        SearchViewCoordinator coordinator,
        CancellationToken cancellationToken,
        string? cursor,
        SearchViewSortOrder? sortOrder,
        string? firstWithFile,
        bool includeFiles = true,
        int limit = ServerProtocol.DefaultNestedPageSize)
    {
        if (Latest(coordinator, viewId, revision, cancellationToken) is not { } at) return NotFound();
        SearchViewPageDto<SearchViewDirectoryDto>? page = coordinator.GetDirectories(viewId, at, cursor, limit, sortOrder, firstWithFile, includeFiles, cancellationToken);
        return page == null
            ? NotFound("The search view directory revision was not found.")
            : Results.Ok(page);
    }

    private static async Task<IResult> GetDirectoryFiles(
        Guid viewId,
        string directoryRef,
        long? revision,
        SearchViewCoordinator coordinator,
        CancellationToken cancellationToken,
        string? cursor,
        int limit = ServerProtocol.DefaultPageSize)
    {
        if (Latest(coordinator, viewId, revision, cancellationToken) is not { } at) return NotFound();
        SearchViewDirectoryFilePageDto? page = coordinator.GetDirectoryFiles(viewId, directoryRef, at, cursor, limit, cancellationToken);
        return page == null
            ? NotFound("The search view directory revision was not found.")
            : Results.Ok(page);
    }

    private static async Task<IResult> RetrieveDirectoryAsync(
        Guid viewId,
        RetrieveSearchViewDirectoryRequestDto request,
        SearchViewCoordinator coordinator,
        CancellationToken cancellationToken)
    {
        JobSummaryDto? job = await coordinator.StartDirectoryRetrievalAsync(
            viewId,
            request,
            cancellationToken).ConfigureAwait(false);
        return job == null
            ? NotFound("The Search View or source workflow was not found.")
            : Results.Accepted($"/api/jobs/{job.JobId}", job);
    }

    private static async Task<IResult> GetTrackGroups(
        Guid viewId,
        long? revision,
        SearchViewCoordinator coordinator,
        CancellationToken cancellationToken,
        string? cursor,
        int limit = ServerProtocol.DefaultPageSize)
    {
        if (Latest(coordinator, viewId, revision, cancellationToken) is not { } at) return NotFound();
        SearchViewPageDto<SearchViewTrackGroupDto>? page = coordinator.GetTrackGroups(viewId, at, cursor, limit, cancellationToken);
        return page == null
            ? NotFound("The track-group revision was not found.")
            : Results.Ok(page);
    }

    private static async Task<IResult> GetTrackGroupOptions(
        Guid viewId,
        string groupRef,
        long? revision,
        SearchViewCoordinator coordinator,
        CancellationToken cancellationToken,
        string? cursor,
        string? filterText,
        string? previousTo,
        string? nextTo,
        int limit = ServerProtocol.DefaultPageSize)
    {
        if (Latest(coordinator, viewId, revision, cancellationToken) is not { } at) return NotFound();
        SearchViewTrackGroupOptionPageDto? page = coordinator.GetTrackGroupOptions(viewId, groupRef, at, cursor, limit, cancellationToken, new(filterText, previousTo, nextTo));
        return page == null
            ? NotFound("The track group revision was not found.")
            : Results.Ok(page);
    }

    // The limit is not last: ASP.NET mixes up endpoints whose parameters differ only in a default, here from GetTrackGroups.
    private static async Task<IResult> GetAlbumGroups(
        Guid viewId,
        long? revision,
        SearchViewCoordinator coordinator,
        string? cursor,
        int limit = ServerProtocol.DefaultNestedPageSize,
        CancellationToken cancellationToken = default)
    {
        if (Latest(coordinator, viewId, revision, cancellationToken) is not { } at) return NotFound();
        SearchViewPageDto<SearchViewAlbumGroupDto>? page = coordinator.GetAlbumGroups(viewId, at, cursor, limit, cancellationToken);
        return page == null
            ? NotFound("The album-group revision was not found.")
            : Results.Ok(page);
    }

    private static IResult GetAlbumGroupOptions(
        Guid viewId,
        string groupRef,
        long? revision,
        SearchViewCoordinator coordinator,
        string? cursor,
        string? filterText,
        string? previousTo,
        string? nextTo,
        int limit = ServerProtocol.DefaultNestedPageSize,
        CancellationToken cancellationToken = default)
    {
        if (Latest(coordinator, viewId, revision, cancellationToken) is not { } at) return NotFound();
        SearchViewAlbumGroupOptionPageDto? page = coordinator.GetAlbumGroupOptions(viewId, groupRef, at, cursor, limit, cancellationToken, new(filterText, previousTo, nextTo));
        return page == null
            ? NotFound("The album group revision was not found.")
            : Results.Ok(page);
    }

    // Page reads default to the view's latest revision; a cursor only continues
    // the revision it came from, so later pages name that revision.
    private static long? Latest(SearchViewCoordinator coordinator, Guid viewId, long? revision, CancellationToken ct)
        => revision ?? coordinator.Get(viewId, ct)?.Revision;

    private static IResult Get(
        Guid viewId,
        SearchViewCoordinator coordinator,
        CancellationToken cancellationToken)
    {
        SearchViewSummaryDto? view = coordinator.Get(viewId, cancellationToken);
        return view == null ? NotFound() : Results.Ok(view);
    }

    private static IResult GetDefinition(
        Guid viewId,
        SearchViewCoordinator coordinator,
        CancellationToken cancellationToken)
    {
        SearchViewDefinitionDto? definition = coordinator.GetDefinition(viewId, cancellationToken);
        return definition == null ? NotFound() : Results.Ok(definition);
    }

    private static IResult GetFiles(
        Guid viewId,
        long? revision,
        SearchViewCoordinator coordinator,
        CancellationToken cancellationToken,
        string? cursor,
        SearchViewSortOrder? sortOrder,
        int limit = ServerProtocol.DefaultPageSize)
    {
        if (Latest(coordinator, viewId, revision, cancellationToken) is not { } at) return NotFound();
        SearchViewPageDto<SearchViewFileDto>? page = coordinator.GetFiles(viewId, at, cursor, limit, sortOrder, cancellationToken: cancellationToken);
        return page == null ? NotFound("The search view revision was not found.") : Results.Ok(page);
    }

    private static async Task<IResult> GetUpdatesAsync(
        Guid viewId,
        long afterRevision,
        bool? waitForChange,
        SearchViewCoordinator coordinator,
        CancellationToken cancellationToken)
    {
        SearchViewUpdateDto? update = await coordinator.GetUpdatesAsync(
            viewId,
            afterRevision,
            waitForChange ?? false,
            cancellationToken).ConfigureAwait(false);
        return update == null ? NotFound() : Results.Ok(update);
    }

    private static IResult? Failure(Exception exception)
        => exception switch
        {
            KeyNotFoundException => NotFound(),
            ArgumentException or ArgumentOutOfRangeException or InvalidDataException
                => Results.BadRequest(new ApiErrorDto(
                    ApiErrors.Text(exception),
                    ApiErrorCodes.InvalidSearchViewRequest)),
            InvalidOperationException => Results.Json(
                new ApiErrorDto(exception.Message, exception is IdempotencyConflictException
                    ? ApiErrorCodes.IdempotencyConflict : ApiErrorCodes.SearchViewConflict),
                statusCode: StatusCodes.Status409Conflict),
            _ => null,
        };

    private static IResult NotFound(string message = "The search view was not found.")
        => Results.NotFound(new ApiErrorDto(message, ApiErrorCodes.SearchViewNotFound));
}
