using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Sockseek.Api;

/// <summary>Keep credentialed HTTP and SignalR negotiation requests on the configured server.</summary>
internal sealed class ServerOriginHandler(Uri origin, HttpMessageHandler inner) : DelegatingHandler(inner)
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri is not { } target || target.Scheme != origin.Scheme
            || target.IdnHost != origin.IdnHost || target.Port != origin.Port || target.UserInfo.Length != 0)
            throw new InvalidOperationException("The daemon client cannot send credentials to another origin.");
        return base.SendAsync(request, ct);
    }
}

/// <summary>
/// Before the first request, asks the daemon which protocol it speaks. A daemon of
/// another version fails every command with one clear error, rather than with
/// responses this client cannot read.
/// </summary>
internal sealed class ProtocolCheckHandler(Uri origin, HttpMessageHandler inner) : DelegatingHandler(inner)
{
    private readonly Uri infoUri = new(origin, "api/server/info");
    private volatile bool compatible;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (!compatible && request.RequestUri?.GetLeftPart(UriPartial.Path) != infoUri.AbsoluteUri)
            await CheckAsync(request, ct).ConfigureAwait(false);
        return await base.SendAsync(request, ct).ConfigureAwait(false);
    }

    private async Task CheckAsync(HttpRequestMessage original, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, infoUri);
        foreach (var header in original.Headers)
            request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        using var response = await base.SendAsync(request, ct).ConfigureAwait(false);
        // The request itself reports an unreachable daemon or refused credentials.
        if (!response.IsSuccessStatusCode)
            return;
        var info = await response.Content.ReadFromJsonAsync(SockseekApiJsonContext.Default.ServerInfoDto, ct).ConfigureAwait(false);
        if (info?.LiveProtocolVersion != LiveProtocol.Version)
            throw new InvalidOperationException(
                $"The daemon at {origin} runs Sockseek {info?.Version ?? "of an unknown version"}, which speaks protocol "
                + $"{info?.LiveProtocolVersion}; this client speaks {LiveProtocol.Version}. Use the same Sockseek version for both.");
        compatible = true;
    }
}


/// <summary>
/// Owns a streamed picture response. Reading the body is explicit; disposing
/// this value releases the HTTP response and any unread network content.
/// </summary>
public sealed class UserPictureResponse : IDisposable
{
    private readonly HttpResponseMessage response;

    internal UserPictureResponse(HttpResponseMessage response)
        => this.response = response;

    public bool NotModified => response.StatusCode == HttpStatusCode.NotModified;
    public string? MediaType => response.Content.Headers.ContentType?.MediaType;
    public long? ContentLength => response.Content.Headers.ContentLength;
    public string? ETag => response.Headers.ETag?.ToString();
    public HttpResponseMessage HttpResponse => response;

    public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
        => response.Content.ReadAsStreamAsync(cancellationToken);

    public void Dispose() => response.Dispose();
}

public sealed record TransferHistoryFilter(
    Guid? JobId = null,
    Guid? WorkflowId = null,
    TransferDirection? Direction = null,
    IReadOnlyList<TransferPhase>? Phases = null,
    TransferTerminalOutcome? TerminalOutcome = null,
    string? Username = null,
    bool IncludeRemoved = false,
    string? GroupRef = null,
    string? FilterText = null);

/// <summary>Exception raised for daemon HTTP responses that intentionally return an API error body.</summary>
public sealed class SockseekApiRequestException : InvalidOperationException
{
    public SockseekApiRequestException(string message)
        : base(message)
    {
    }

    public SockseekApiRequestException(
        HttpStatusCode statusCode,
        string? code,
        string message)
        : base(message)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public HttpStatusCode? StatusCode { get; }

    public string? Code { get; }
}

/// <summary>
/// Reusable HTTP client for daemon snapshots, commands, and history queries.
/// Pair it with <see cref="SockseekLiveClient"/> for SignalR live monitoring.
/// </summary>
public sealed class SockseekApiClient
{
    private readonly HttpClient http;
    private readonly JsonSerializerOptions jsonOptions;

    public SockseekApiClient(HttpClient http, JsonSerializerOptions? jsonOptions = null)
    {
        this.http = http;
        this.jsonOptions = jsonOptions ?? SockseekApiJson.CreateSerializerOptions();
    }

    /// <summary>Normalizes user-entered daemon URLs and applies the default daemon port when none is specified.</summary>
    public static Uri NormalizeServerUrl(string serverUrl)
    {
        var value = serverUrl.Trim();
        bool explicitScheme = value.Contains("://", StringComparison.Ordinal);
        if (!explicitScheme)
            value = "http://" + value;

        var builder = new UriBuilder(value);
        if (!explicitScheme)
        {
            var authority = value["http://".Length..].Split('/', 2)[0];
            // A colon after the closing IPv6 bracket (or in a plain host) specifies a port.
            if (authority.LastIndexOf(':') <= authority.LastIndexOf(']')) builder.Port = 5030;
        }

        if (builder.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(builder.UserName)
            || !string.IsNullOrEmpty(builder.Password) || !string.IsNullOrEmpty(builder.Query)
            || !string.IsNullOrEmpty(builder.Fragment))
            throw new ArgumentException("Use an HTTP(S) server URL without credentials, query or fragment.");

        if (!builder.Path.EndsWith('/'))
            builder.Path += "/";

        return builder.Uri;
    }

    /// <summary>Creates an <see cref="HttpClient"/> with a normalized daemon base address.</summary>
    public static HttpClient CreateHttpClient(string serverUrl, string? apiKey = null)
    {
        // Never forward a credential to a redirect target. The operator supplies the canonical URL.
        var origin = NormalizeServerUrl(serverUrl);
        var http = new HttpClient(new ServerOriginHandler(origin,
                new ProtocolCheckHandler(origin, new HttpClientHandler { AllowAutoRedirect = false })))
            { BaseAddress = origin };
        if (apiKey is not null)
        {
            if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Any(char.IsControl))
            {
                http.Dispose();
                throw new ArgumentException("The remote API key is empty or contains invalid characters.");
            }
            http.DefaultRequestHeaders.Add("X-API-Key", apiKey);
        }
        return http;
    }

    public Task<IReadOnlyList<ApiKeyDto>> GetApiKeysAsync(CancellationToken ct = default)
        => GetRequiredAsync<IReadOnlyList<ApiKeyDto>>("api/auth/keys", ct);

    public Task<CreatedApiKeyDto> CreateApiKeyAsync(string name, IReadOnlyList<ApiKeyScope>? scopes = null, CancellationToken ct = default)
        => PostRequiredAsync<CreatedApiKeyDto, CreateApiKeyRequestDto>("api/auth/keys", new(name, scopes), ct);

    public Task RevokeApiKeyAsync(Guid id, CancellationToken ct = default)
        => DeleteRequiredAsync($"api/auth/keys/{id}", ct);

    public Task<DaemonSettingsDto> GetSettingsAsync(CancellationToken ct = default)
        => GetRequiredAsync<DaemonSettingsDto>("api/settings", ct);

    public async Task<DaemonSettingsDto> UpdateSettingsAsync(DaemonSettingsUpdateDto update, CancellationToken ct = default)
    {
        using var response = await http.PatchAsJsonAsync("api/settings", update, jsonOptions, ct);
        await EnsureSuccessAsync(response, ct);
        return await ReadRequiredAsync<DaemonSettingsDto>(response, ct);
    }

    public Task<ServerInfoDto> GetServerInfoAsync(CancellationToken ct = default)
        => GetRequiredAsync<ServerInfoDto>("api/server/info", ct);

    public Task<StateSnapshotDto> GetDaemonSnapshotAsync(CancellationToken ct = default, DaemonStateDetail detail = DaemonStateDetail.Full)
        => GetRequiredAsync<StateSnapshotDto>($"api/daemon/snapshot?detail={detail}", ct);

    public Task<StateSnapshotDto> GetWorkflowSnapshotAsync(
        Guid workflowId,
        CancellationToken ct = default)
        => GetRequiredAsync<StateSnapshotDto>($"api/workflows/{workflowId}/snapshot", ct);

    public Task<StateSnapshotDto> GetConversationSnapshotAsync(
        Guid conversationId, CancellationToken ct = default)
        => GetRequiredAsync<StateSnapshotDto>(
            $"api/chat/conversations/{conversationId}/snapshot", ct);

    public Task<StateSnapshotDto> GetRoomSnapshotAsync(
        Guid roomId, CancellationToken ct = default)
        => GetRequiredAsync<StateSnapshotDto>($"api/chat/rooms/{roomId}/snapshot", ct);

    /// <summary>Submits a job. The draft's kind selects what runs.</summary>
    public Task<JobSummaryDto> SubmitJobAsync(JobRequestDto request, CancellationToken ct = default)
        => PostJobAsync("api/jobs", request, ct);

    public Task<JobSummaryDto> SubmitJobAsync(JobDraftDto job, SubmissionOptionsDto? options = null, CancellationToken ct = default)
        => SubmitJobAsync(new JobRequestDto(job, options), ct);

    /// <summary>Resolves UI-safe effective settings without creating a workflow or runtime job.</summary>
    public async Task<ResolveEffectiveSettingsResponseDto> ResolveEffectiveSettingsAsync(
        JobRequestDto request,
        CancellationToken ct = default)
    {
        using var response = await http.PostAsJsonAsync(
            "api/jobs/effective-settings",
            request,
            jsonOptions,
            ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<ResolveEffectiveSettingsResponseDto>(
            jsonOptions,
            ct) ?? throw new SockseekApiRequestException("The daemon returned an empty effective-settings response.");
    }

    public Task<CreateJobPreviewResponseDto> CreateJobPreviewAsync(
        JobRequestDto request,
        CancellationToken ct = default)
        => PostRequiredAsync<CreateJobPreviewResponseDto, JobRequestDto>(
            "api/job-previews",
            request,
            ct);

    public async Task<InputArtifactDto> UploadInputArtifactAsync(
        Stream content,
        string? originalName = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "api/input-artifacts"
                + (string.IsNullOrEmpty(originalName)
                    ? ""
                    : "?fileName=" + Uri.EscapeDataString(originalName)));
        request.Content = new StreamContent(content);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using HttpResponseMessage response = await http.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            ct);
        await EnsureSuccessAsync(response, ct);
        return await ReadRequiredAsync<InputArtifactDto>(response, ct);
    }

    public Task<JobPreviewSummaryDto?> GetJobPreviewAsync(
        Guid previewId,
        CancellationToken ct = default,
        bool waitForCompletion = false)
        => GetOptionalAsync<JobPreviewSummaryDto>(
            $"api/job-previews/{previewId}" + (waitForCompletion ? "?waitForCompletion=true" : ""), ct);

    public async Task<PageDto<JobPreviewNodeDto>?> GetJobPreviewNodesPageAsync(
        Guid previewId,
        string? parentRef = null,
        string? cursor = null,
        int limit = ServerProtocol.DefaultJobPageSize,
        CancellationToken ct = default)
    {
        string url = $"api/job-previews/{previewId}/nodes?limit={limit.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            + QueryPart("parentRef", parentRef)
            + QueryPart("cursor", cursor);
        return await GetOptionalAsync<PageDto<JobPreviewNodeDto>>(url, ct);
    }

    public Task<CommitJobPreviewResponseDto> CommitJobPreviewAsync(
        Guid previewId,
        CommitJobPreviewRequestDto request,
        CancellationToken ct = default)
        => PostRequiredAsync<CommitJobPreviewResponseDto, CommitJobPreviewRequestDto>(
            $"api/job-previews/{previewId}/commit",
            request,
            ct);

    /// <summary>
    /// Creates a disk-backed projection that can be read while its source
    /// search is still running. The returned revision is immutable.
    /// </summary>
    public Task<SearchViewSummaryDto> CreateSearchViewAsync(
        Guid jobId,
        CreateSearchViewRequestDto request,
        CancellationToken ct = default)
        => PostRequiredAsync<SearchViewSummaryDto, CreateSearchViewRequestDto>(
            $"api/jobs/{jobId}/search-views",
            request,
            ct);

    public Task<SearchViewSummaryDto?> GetSearchViewAsync(
        Guid viewId,
        CancellationToken ct = default)
        => GetOptionalAsync<SearchViewSummaryDto>($"api/search-views/{viewId}", ct);

    public Task<SearchViewRevisionLifetimeDto?> GetSearchViewRevisionLifetimeAsync(
        Guid viewId, long revision, CancellationToken ct = default)
        => GetOptionalAsync<SearchViewRevisionLifetimeDto>(
            $"api/search-views/{viewId}/revisions/{revision}/lifetime", ct);

    public Task<SearchViewDefinitionDto?> GetSearchViewDefinitionAsync(
        Guid viewId,
        CancellationToken ct = default)
        => GetOptionalAsync<SearchViewDefinitionDto>(
            $"api/search-views/{viewId}/definition", ct);

    public Task<SearchViewPageDto<SearchViewFileDto>?> GetSearchViewFilesAsync(
        Guid viewId,
        long revision,
        string? cursor = null,
        int limit = ServerProtocol.DefaultPageSize,
        SearchViewSortOrder? sortOrder = null,
        CancellationToken ct = default)
        => GetOptionalAsync<SearchViewPageDto<SearchViewFileDto>>(
            $"api/search-views/{viewId}/files"
            + $"?revision={revision.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            + $"&limit={limit.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            + QueryPart("cursor", cursor)
            + QueryPart("sortOrder", sortOrder?.ToString()),
            ct);

    public Task<SearchViewPageDto<SearchViewDirectoryDto>?> GetSearchViewDirectoriesAsync(
        Guid viewId,
        long revision,
        string? cursor = null,
        int limit = ServerProtocol.DefaultNestedPageSize,
        SearchViewSortOrder? sortOrder = null,
        CancellationToken ct = default)
        => GetOptionalAsync<SearchViewPageDto<SearchViewDirectoryDto>>(
            $"api/search-views/{viewId}/directories"
            + $"?revision={revision.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            + $"&limit={limit.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            + QueryPart("cursor", cursor)
            + QueryPart("sortOrder", sortOrder?.ToString()),
            ct);

    public Task<SearchViewDirectoryFilePageDto?> GetSearchViewDirectoryFilesAsync(
        Guid viewId,
        string directoryRef,
        long revision,
        string? cursor = null,
        int limit = ServerProtocol.DefaultPageSize,
        CancellationToken ct = default)
        => GetOptionalAsync<SearchViewDirectoryFilePageDto>(
            $"api/search-views/{viewId}/directories/{Uri.EscapeDataString(directoryRef)}/files"
            + $"?revision={revision.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            + $"&limit={limit.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            + QueryPart("cursor", cursor),
            ct);

    public Task<JobSummaryDto> RetrieveSearchViewDirectoryAsync(
        Guid viewId,
        RetrieveSearchViewDirectoryRequestDto request,
        CancellationToken ct = default)
        => PostRequiredAsync<JobSummaryDto, RetrieveSearchViewDirectoryRequestDto>(
            $"api/search-views/{viewId}/directories/retrieve",
            request,
            ct);

    public Task<SearchViewPageDto<SearchViewTrackGroupDto>?> GetSearchViewTrackGroupsAsync(
        Guid viewId,
        long revision,
        string? cursor = null,
        int limit = ServerProtocol.DefaultPageSize,
        CancellationToken ct = default)
        => GetOptionalAsync<SearchViewPageDto<SearchViewTrackGroupDto>>(
            $"api/search-views/{viewId}/track-groups"
            + $"?revision={revision.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            + $"&limit={limit.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            + QueryPart("cursor", cursor),
            ct);

    public Task<SearchViewTrackGroupOptionPageDto?> GetSearchViewTrackGroupOptionsAsync(
        Guid viewId,
        string groupRef,
        long revision,
        string? cursor = null,
        int limit = ServerProtocol.DefaultPageSize,
        CancellationToken ct = default,
        SearchViewGroupOptionQuery? query = null)
        => GetOptionalAsync<SearchViewTrackGroupOptionPageDto>(
            $"api/search-views/{viewId}/track-groups/{Uri.EscapeDataString(groupRef)}/options"
            + $"?revision={revision.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            + $"&limit={limit.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            + QueryPart("cursor", cursor) + OptionQueryParts(query),
            ct);

    public Task<SearchViewPageDto<SearchViewAlbumGroupDto>?> GetSearchViewAlbumGroupsAsync(
        Guid viewId,
        long revision,
        string? cursor = null,
        int limit = ServerProtocol.DefaultNestedPageSize,
        CancellationToken ct = default)
        => GetOptionalAsync<SearchViewPageDto<SearchViewAlbumGroupDto>>(
            $"api/search-views/{viewId}/album-groups"
            + $"?revision={revision.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            + $"&limit={limit.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            + QueryPart("cursor", cursor),
            ct);

    public Task<SearchViewAlbumGroupOptionPageDto?> GetSearchViewAlbumGroupOptionsAsync(
        Guid viewId,
        string groupRef,
        long revision,
        string? cursor = null,
        int limit = ServerProtocol.DefaultNestedPageSize,
        CancellationToken ct = default,
        SearchViewGroupOptionQuery? query = null)
        => GetOptionalAsync<SearchViewAlbumGroupOptionPageDto>(
            $"api/search-views/{viewId}/album-groups/{Uri.EscapeDataString(groupRef)}/options"
            + $"?revision={revision.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            + $"&limit={limit.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            + QueryPart("cursor", cursor) + OptionQueryParts(query),
            ct);

    public Task<SearchViewUpdateDto?> GetSearchViewUpdatesAsync(
        Guid viewId,
        long afterRevision,
        bool waitForChange = false,
        CancellationToken ct = default)
        => GetOptionalAsync<SearchViewUpdateDto>(
            $"api/search-views/{viewId}/updates"
            + $"?afterRevision={afterRevision.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            + (waitForChange ? "&waitForChange=true" : ""),
            ct);

    public Task<ResolveSearchViewChosenOptionsResponseDto> ResolveSearchViewChosenOptionsAsync(
        Guid viewId,
        ResolveSearchViewChosenOptionsRequestDto request,
        CancellationToken ct = default)
        => PostRequiredAsync<ResolveSearchViewChosenOptionsResponseDto, ResolveSearchViewChosenOptionsRequestDto>(
            $"api/search-views/{viewId}/chosen-options/resolve",
            request,
            ct);

    public Task<CommitSearchViewSelectionResponseDto> CommitSearchViewSelectionAsync(
        Guid viewId,
        CommitSearchViewSelectionRequestDto request,
        CancellationToken ct = default)
        => PostRequiredAsync<CommitSearchViewSelectionResponseDto, CommitSearchViewSelectionRequestDto>(
            $"api/search-views/{viewId}/commit",
            request,
            ct);

    public Task<ResolveSearchViewSelectionSettingsResponseDto> ResolveSearchViewSelectionSettingsAsync(
        Guid viewId,
        ResolveSearchViewSelectionSettingsRequestDto request,
        CancellationToken ct = default)
        => PostRequiredAsync<ResolveSearchViewSelectionSettingsResponseDto, ResolveSearchViewSelectionSettingsRequestDto>(
            $"api/search-views/{viewId}/selection-settings",
            request,
            ct);

    public Task<CountSearchViewSelectionResponseDto> CountSearchViewSelectionAsync(
        Guid viewId,
        CountSearchViewSelectionRequestDto request,
        CancellationToken ct = default)
        => PostRequiredAsync<CountSearchViewSelectionResponseDto, CountSearchViewSelectionRequestDto>(
            $"api/search-views/{viewId}/selection-counts",
            request,
            ct);

    /// <summary>Returns available daemon profiles.</summary>
    public async Task<IReadOnlyList<ProfileSummaryDto>> GetProfilesAsync(CancellationToken ct = default)
    {
        using var response = await http.GetAsync("api/profiles", ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<IReadOnlyList<ProfileSummaryDto>>(jsonOptions, ct) ?? [];
    }

    public async Task<IReadOnlyList<JobSummaryDto>> GetJobsAsync(
        JobQuery query,
        CancellationToken ct = default)
    {
        var jobs = new List<JobSummaryDto>();
        string? cursor = null;
        do
        {
            var page = await GetJobsPageAsync(query, cursor, limit: 200, ct);
            jobs.AddRange(page.Items);
            cursor = page.NextCursor;
        }
        while (cursor != null);
        return jobs;
    }

    public async Task<PageDto<JobSummaryDto>> GetJobsPageAsync(
        JobQuery query,
        string? cursor = null,
        int limit = ServerProtocol.DefaultJobPageSize,
        CancellationToken ct = default)
    {
        var url = "api/jobs"
            + $"?includeAll={query.IncludeAll.ToString().ToLowerInvariant()}"
            + QueryPart("lifecycleState", query.LifecycleState?.ToString())
            + QueryPart("terminalOutcome", query.TerminalOutcome?.ToString())
            + QueryPart("kind", query.Kind?.ToString())
            + string.Concat(query.ExcludeKinds?.Select(kind => QueryPart("excludeKinds", kind.ToString())) ?? [])
            + QueryPart("workflowId", query.WorkflowId?.ToString())
            + QueryPart("parentJobId", query.ParentJobId?.ToString())
            + QueryPart("submissionId", query.SubmissionId?.ToString())
            + QueryPart("newestFirst", query.NewestFirst.ToString().ToLowerInvariant())
            + QueryPart("excludeExtractResults", query.ExcludeExtractResults.ToString().ToLowerInvariant())
            + QueryPart("cursor", cursor)
            + QueryPart("limit", limit.ToString(System.Globalization.CultureInfo.InvariantCulture));

        return await GetRequiredAsync<PageDto<JobSummaryDto>>(url, ct);
    }

    public async Task<JobListUpdateDto> GetJobListSnapshotAsync(JobListScopeDto scope, CancellationToken ct = default)
    {
        using var response = await http.PostAsJsonAsync("api/jobs/snapshot", scope, jsonOptions, ct);
        await EnsureSuccessAsync(response, ct);
        return await ReadRequiredAsync<JobListUpdateDto>(response, ct);
    }

    public Task<string?> GetJobFailureDetailAsync(Guid jobId, CancellationToken ct = default)
        => GetOptionalAsync<string>($"api/jobs/{jobId}/failure-detail", ct);

    public Task<JobDetailDto?> GetJobDetailAsync(Guid jobId, CancellationToken ct = default)
        => GetOptionalAsync<JobDetailDto>($"api/jobs/{jobId}", ct);

    public async Task<IReadOnlyList<JobSummaryDto>> LookupJobsAsync(JobLookupRequestDto request, CancellationToken ct = default)
    {
        using var response = await http.PostAsJsonAsync("api/jobs/lookup", request, jsonOptions, ct);
        await EnsureSuccessAsync(response, ct);
        return await ReadRequiredAsync<IReadOnlyList<JobSummaryDto>>(response, ct);
    }

    public Task<DirectoryManifestPageDto?> GetDirectoryManifestAsync(
        Guid jobId,
        int? attemptNumber = null,
        int afterOrdinal = -1,
        int limit = ServerProtocol.DefaultPageSize,
        CancellationToken ct = default)
        => GetOptionalAsync<DirectoryManifestPageDto>(
            $"api/jobs/{jobId}/directory-files?afterOrdinal={afterOrdinal}&limit={limit}"
            + (attemptNumber is { } attempt ? $"&attemptNumber={attempt}" : ""), ct);

    public async Task<JobDetailDto?> GetJobDetailByDisplayIdAsync(int displayId, Guid? workflowId = null, CancellationToken ct = default)
    {
        if (workflowId is not Guid id)
            return null;

        return await GetOptionalAsync<JobDetailDto>(
            $"api/workflows/{id}/jobs/display/{displayId}", ct);
    }

    public Task<WorkflowDetailDto?> GetWorkflowAsync(Guid workflowId, CancellationToken ct = default)
        => GetOptionalAsync<WorkflowDetailDto>($"api/workflows/{workflowId}", ct);

    public Task<SubmissionDetailDto?> GetSubmissionAsync(
        Guid submissionId,
        CancellationToken ct = default)
        => GetOptionalAsync<SubmissionDetailDto>($"api/submissions/{submissionId}", ct);

    public Task<DeleteCompletedJobsResponseDto> DeleteCompletedJobsAsync(
        CompletedJobCategory category, CancellationToken ct = default)
        => PostRequiredAsync<DeleteCompletedJobsResponseDto, DeleteCompletedJobsRequestDto>(
            "api/jobs/delete-completed", new(category), ct);

    public Task DeleteSubmissionAsync(Guid submissionId, CancellationToken ct = default)
        => DeleteRequiredAsync($"api/submissions/{submissionId}", ct);

    public async Task<JobSummaryDto?> RerunSubmissionAsync(
        Guid submissionId,
        CancellationToken ct = default,
        bool extractAgain = false)
    {
        using var response = await http.PostAsync($"api/submissions/{submissionId}/rerun{(extractAgain ? "?extractAgain=true" : "")}", null, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        await EnsureSuccessAsync(response, ct);
        return await ReadRequiredAsync<JobSummaryDto>(response, ct);
    }

    public async Task<TransferTimelinePageDto> GetTransfersPageAsync(
        TransferHistoryFilter? query = null,
        string? cursor = null,
        int limit = ServerProtocol.DefaultPageSize,
        CancellationToken ct = default)
    {
        query ??= new TransferHistoryFilter();
        string url = "api/transfers?limit=" + limit.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + QueryPart("jobId", query.JobId?.ToString())
            + QueryPart("workflowId", query.WorkflowId?.ToString())
            + QueryPart("direction", query.Direction?.ToString())
            + string.Concat((query.Phases ?? []).Select(phase => QueryPart("phase", phase.ToString())))
            + QueryPart("terminalOutcome", query.TerminalOutcome?.ToString())
            + QueryPart("username", query.Username)
            + QueryPart("groupRef", query.GroupRef)
            + QueryPart("filterText", query.FilterText)
            + QueryPart("includeRemoved", query.IncludeRemoved.ToString().ToLowerInvariant())
            + QueryPart("cursor", cursor);
        return await GetRequiredAsync<TransferTimelinePageDto>(url, ct);
    }

    public Task<TransferTimelineUpdateDto> GetTransferTimelineAsync(
        TransferTimelineScopeDto scope, CancellationToken ct = default)
        => PostRequiredAsync<TransferTimelineUpdateDto, TransferTimelineScopeDto>(
            "api/transfers/timeline", scope, ct);

    public Task<TransferAnalyticsDto> GetTransferAnalyticsAsync(
        string range = "24h",
        CancellationToken ct = default)
        => GetRequiredAsync<TransferAnalyticsDto>(
            "api/transfers/analytics?range=" + Uri.EscapeDataString(range),
            ct);

    public Task<TransferDetailDto?> GetTransferAsync(
        Guid transferId,
        CancellationToken ct = default)
        => GetOptionalAsync<TransferDetailDto>(
            $"api/transfers/{transferId}", ct);

    public Task<TransferCommandReceiptDto> CancelTransfersAsync(
        BulkCancelTransfersRequestDto request,
        CancellationToken ct = default)
        => PostRequiredAsync<TransferCommandReceiptDto, BulkCancelTransfersRequestDto>(
            "api/transfers/cancel",
            request,
            ct);

    public Task RemoveTransferAsync(Guid transferId, CancellationToken ct = default)
        => DeleteRequiredAsync($"api/transfers/{transferId}", ct);

    public Task<TransferCommandReceiptDto> RemoveTransfersAsync(
        RemoveTransfersRequestDto request,
        CancellationToken ct = default)
        => PostRequiredAsync<TransferCommandReceiptDto, RemoveTransfersRequestDto>(
            "api/transfers/remove",
            request,
            ct);

    public Task<SharingStateDto> GetSharingAsync(CancellationToken ct = default)
        => GetRequiredAsync<SharingStateDto>("api/sharing", ct);

    public Task<PageDto<BrowseDirectoryEntryDto>> GetSharedDirectoriesAsync(
        Guid generationId, long? parentId = null, string? cursor = null,
        int limit = ServerProtocol.DefaultNestedPageSize, CancellationToken ct = default)
        => GetRequiredAsync<PageDto<BrowseDirectoryEntryDto>>(
            $"api/sharing/catalogs/{generationId}/directories?limit={limit}"
            + QueryPart("parentId", parentId?.ToString(System.Globalization.CultureInfo.InvariantCulture))
            + QueryPart("cursor", cursor), ct);

    public Task<PageDto<BrowseFileEntryDto>> GetSharedFilesAsync(
        Guid generationId, long directoryId, string? cursor = null,
        int limit = ServerProtocol.DefaultPageSize, CancellationToken ct = default)
        => GetRequiredAsync<PageDto<BrowseFileEntryDto>>(
            $"api/sharing/catalogs/{generationId}/directories/{directoryId}/files?limit={limit}"
            + QueryPart("cursor", cursor), ct);

    public Task<BrowseSearchPageDto> SearchSharesAsync(
        Guid generationId, string query, string? cursor = null,
        int limit = ServerProtocol.DefaultNestedPageSize, CancellationToken ct = default)
        => GetRequiredAsync<BrowseSearchPageDto>(
            $"api/sharing/catalogs/{generationId}/search?query={Uri.EscapeDataString(query)}&limit={limit}"
            + QueryPart("cursor", cursor), ct);

    public Task<SoulseekClientStatusDto> LogOutOfSoulseekAsync(CancellationToken ct = default)
        => PostWithoutBodyAsync<SoulseekClientStatusDto>("api/soulseek/logout", ct);

    public Task<SoulseekClientStatusDto> LogInToSoulseekAsync(CancellationToken ct = default)
        => PostWithoutBodyAsync<SoulseekClientStatusDto>("api/soulseek/login", ct);

    public async Task<StartShareScanResponseDto> StartShareScanAsync(
        CancellationToken ct = default)
        => await PostWithoutBodyAsync<StartShareScanResponseDto>(
            "api/sharing/scans",
            ct);

    public async Task<ShareScanStateDto> CancelShareScanAsync(
        Guid scanId,
        CancellationToken ct = default)
        => await PostWithoutBodyAsync<ShareScanStateDto>(
            $"api/sharing/scans/{scanId}/cancel",
            ct);

    /// <summary>What a job asked for, to change and run again.</summary>
    public Task<JobRerunDraftDto> GetJobRerunDraftAsync(Guid jobId, CancellationToken ct = default)
        => GetRequiredAsync<JobRerunDraftDto>($"api/jobs/{jobId}/rerun-draft", ct);

    /// <param name="edited">The job's rerun draft, changed.</param>
    public Task<JobSummaryDto> RunJobAgainAsync(Guid jobId, JobRerunDraftDto edited, CancellationToken ct = default)
        => PostRequiredAsync<JobSummaryDto, JobRerunDraftDto>($"api/jobs/{jobId}/rerun", edited, ct);

    /// <param name="extractAgain">Read the job's source as it is now instead of replaying its saved items.</param>
    public Task<JobSummaryDto> RunJobAgainAsync(Guid jobId, CancellationToken ct = default, bool extractAgain = false)
        => PostWithoutBodyAsync<JobSummaryDto>($"api/jobs/{jobId}/rerun{(extractAgain ? "?extractAgain=true" : "")}", ct);

    public Task<JobSummaryDto> RetryDirectoryAsync(Guid jobId, CancellationToken ct = default)
        => PostWithoutBodyAsync<JobSummaryDto>($"api/jobs/{jobId}/retry-directory", ct);

    public Task<JobSummaryDto> RetryTransferAsync(Guid transferId, CancellationToken ct = default)
        => PostWithoutBodyAsync<JobSummaryDto>($"api/transfers/{transferId}/retry", ct);

    public async Task<TransferStateDto> CancelTransferAsync(
        Guid transferId,
        CancellationToken ct = default)
        => await PostWithoutBodyAsync<TransferStateDto>(
            $"api/transfers/{transferId}/cancel",
            ct);

    public Task<PageDto<TransferAttemptHistoryDto>?> GetTransferAttemptsPageAsync(
        Guid transferId,
        string? cursor = null,
        int limit = ServerProtocol.DefaultPageSize,
        CancellationToken ct = default)
        => GetOptionalAsync<PageDto<TransferAttemptHistoryDto>>(
            $"api/transfers/{transferId}/attempts?limit={limit}" + QueryPart("cursor", cursor), ct);

    public async Task<PersistenceIntegrityResultDto> CheckPersistenceIntegrityAsync(CancellationToken ct = default)
        => await PostWithoutBodyAsync<PersistenceIntegrityResultDto>("api/persistence/integrity", ct);

    public async Task<PersistenceBackupResultDto> BackupPersistenceAsync(
        PersistenceBackupRequestDto request,
        CancellationToken ct = default)
        => await PostRequiredAsync<PersistenceBackupResultDto, PersistenceBackupRequestDto>(
            "api/persistence/backup", request, ct);

    public async Task<PersistenceCheckpointResultDto> CheckpointPersistenceAsync(CancellationToken ct = default)
        => await PostWithoutBodyAsync<PersistenceCheckpointResultDto>("api/persistence/checkpoint", ct);

    public async Task<PersistenceRetentionResultDto> RunPersistenceRetentionAsync(CancellationToken ct = default)
        => await PostWithoutBodyAsync<PersistenceRetentionResultDto>("api/persistence/retention", ct);

    /// <summary>Starts new downloads from files or a folder among a job's results.</summary>
    public Task<IReadOnlyList<JobSummaryDto>?> StartDownloadsAsync(Guid sourceJobId, JobResultSelectionDto request, CancellationToken ct = default)
        => PostOptionalAsync<IReadOnlyList<JobSummaryDto>, JobResultSelectionDto>($"api/jobs/{sourceJobId}/downloads", request, ct);

    /// <summary>
    /// Answers a job that is awaiting a selection; the same job continues.
    /// Null when the job is unknown or is not taking an answer.
    /// </summary>
    public async Task<IReadOnlyList<JobSummaryDto>?> ResumeSelectionAsync(Guid jobId, JobResultSelectionDto request, CancellationToken ct = default)
    {
        try
        {
            return await PostOptionalAsync<IReadOnlyList<JobSummaryDto>, JobResultSelectionDto>($"api/jobs/{jobId}/selection", request, ct);
        }
        catch (SockseekApiRequestException exception) when (exception.StatusCode == HttpStatusCode.Conflict)
        {
            return null;
        }
    }

    public Task<bool> CompleteManualSelectionAsync(Guid jobId, CancellationToken ct = default)
        => PostIfFoundAsync($"api/jobs/{jobId}/selection/complete", ct);

    public Task<bool> SkipManualSelectionAsync(Guid jobId, CancellationToken ct = default)
        => PostIfFoundAsync($"api/jobs/{jobId}/selection/skip", ct);

    public Task<bool> CancelJobAsync(Guid jobId, CancellationToken ct = default)
        => PostIfFoundAsync($"api/jobs/{jobId}/cancel", ct);

    public async Task<bool> CancelJobByDisplayIdAsync(int displayId, Guid? workflowId = null, CancellationToken ct = default)
        => await FindJobIdByDisplayIdAsync(displayId, workflowId, ct) is Guid jobId && await CancelJobAsync(jobId, ct);

    // Display IDs are what people type; every action is addressed by job ID.
    private async Task<Guid?> FindJobIdByDisplayIdAsync(int displayId, Guid? workflowId, CancellationToken ct)
    {
        if (workflowId is Guid)
            return (await GetJobDetailByDisplayIdAsync(displayId, workflowId, ct))?.Summary.JobId;
        var jobs = await GetJobsAsync(new JobQuery(null, null, null, null, IncludeAll: true), ct);
        return jobs.FirstOrDefault(job => job.Display.DisplayId == displayId)?.JobId;
    }

    public async Task<int> CancelAllJobsAsync(CancellationToken ct = default)
    {
        using var response = await http.PostAsync("api/jobs/cancel-all", null, ct);
        await EnsureSuccessAsync(response, ct);
        var result = await ReadRequiredAsync<CancelJobsResponseDto>(response, ct);
        return result.Cancelled;
    }

    public async Task<int> CancelWorkflowAsync(Guid workflowId, CancellationToken ct = default)
    {
        using var response = await http.PostAsync($"api/workflows/{workflowId}/cancel", null, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return 0;

        await EnsureSuccessAsync(response, ct);
        var result = await ReadRequiredAsync<CancelJobsResponseDto>(response, ct);
        return result.Cancelled;
    }

    public Task<ChatRuntimeStateDto> GetChatStatusAsync(CancellationToken ct = default)
        => GetRequiredAsync<ChatRuntimeStateDto>("api/chat", ct);

    public Task<UserProfileDto> GetUserProfileAsync(
        string username,
        bool refresh = false,
        CancellationToken ct = default)
        => GetRequiredAsync<UserProfileDto>(
            $"api/users/{Uri.EscapeDataString(username)}/profile?refresh={refresh.ToString().ToLowerInvariant()}",
            ct);

    public Task<IReadOnlyList<UserHistoryEntryDto>> GetUserHistoryAsync(CancellationToken ct = default)
        => GetRequiredAsync<IReadOnlyList<UserHistoryEntryDto>>("api/users/history", ct);

    public async Task RecordUserHistoryEntryAsync(string username, CancellationToken ct = default)
    {
        using var response = await http.PutAsync($"api/users/history/{Uri.EscapeDataString(username)}", null, ct);
        await EnsureSuccessAsync(response, ct);
    }

    public Task RemoveUserHistoryEntryAsync(string username, CancellationToken ct = default)
        => DeleteRequiredAsync($"api/users/history/{Uri.EscapeDataString(username)}", ct);

    public Task<UserPresenceDto> GetUserPresenceAsync(
        string username,
        CancellationToken ct = default)
        => GetRequiredAsync<UserPresenceDto>(
            $"api/users/{Uri.EscapeDataString(username)}/presence",
            ct);

    public async Task<UserPictureResponse> GetUserPictureAsync(
        string username,
        string? ifNoneMatch = null,
        CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"api/users/{Uri.EscapeDataString(username)}/picture");
        if (!string.IsNullOrEmpty(ifNoneMatch))
            request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);

        HttpResponseMessage response = await http.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotModified)
            return new UserPictureResponse(response);
        try
        {
            await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
            return new UserPictureResponse(response);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    public Task<UserBrowseDto> StartUserBrowseAsync(
        string username,
        bool refresh = false,
        CancellationToken ct = default)
        => PostRequiredAsync<UserBrowseDto, StartUserBrowseRequestDto>(
            $"api/users/{Uri.EscapeDataString(username)}/browses",
            new StartUserBrowseRequestDto(refresh),
            ct);

    public Task<UserBrowseDto> GetUserBrowseAsync(
        Guid browseId,
        CancellationToken ct = default)
        => GetRequiredAsync<UserBrowseDto>($"api/user-browses/{browseId}", ct);

    public Task<StateSnapshotDto> GetUserBrowseSnapshotAsync(
        Guid browseId,
        CancellationToken ct = default)
        => GetRequiredAsync<StateSnapshotDto>($"api/user-browses/{browseId}/snapshot", ct);

    public Task<UserBrowseDto> CancelUserBrowseAsync(
        Guid browseId,
        CancellationToken ct = default)
        => PostWithoutBodyAsync<UserBrowseDto>($"api/user-browses/{browseId}/cancel", ct);

    public async Task<PageDto<BrowseDirectoryEntryDto>> GetUserShareDirectoriesAsync(
        Guid browseId,
        long? parentId = null,
        string? query = null,
        bool recursive = false,
        string? cursor = null,
        int limit = ServerProtocol.DefaultNestedPageSize,
        CancellationToken ct = default)
    {
        string url = $"api/user-browses/{browseId}/directories?limit={limit}&recursive={recursive.ToString().ToLowerInvariant()}"
            + QueryPart("parentId", parentId?.ToString(System.Globalization.CultureInfo.InvariantCulture))
            + QueryPart("query", query)
            + QueryPart("cursor", cursor);
        return await GetRequiredAsync<PageDto<BrowseDirectoryEntryDto>>(url, ct);
    }

    public Task<BrowseDirectoryEntryDto> GetUserShareDirectoryAsync(
        Guid browseId,
        long directoryId,
        CancellationToken ct = default)
        => GetRequiredAsync<BrowseDirectoryEntryDto>(
            $"api/user-browses/{browseId}/directories/{directoryId}", ct);

    public async Task<PageDto<BrowseFileEntryDto>> GetUserShareFilesAsync(
        Guid browseId,
        long directoryId,
        string? query = null,
        string? cursor = null,
        int limit = ServerProtocol.DefaultPageSize,
        CancellationToken ct = default)
    {
        string url = $"api/user-browses/{browseId}/directories/{directoryId}/files?limit={limit}"
            + QueryPart("query", query)
            + QueryPart("cursor", cursor);
        return await GetRequiredAsync<PageDto<BrowseFileEntryDto>>(url, ct);
    }

    public async Task<BrowseSearchPageDto> SearchUserSharesAsync(
        Guid browseId,
        string query,
        string? cursor = null,
        int limit = ServerProtocol.DefaultNestedPageSize,
        CancellationToken ct = default)
    {
        string url = $"api/user-browses/{browseId}/search?limit={limit}"
            + QueryPart("query", query)
            + QueryPart("cursor", cursor);
        return await GetRequiredAsync<BrowseSearchPageDto>(url, ct);
    }

    public Task<ResolveEffectiveSettingsResponseDto> ResolveUserShareDownloadSettingsAsync(
        SubmissionOptionsDto options,
        CancellationToken ct = default)
        => PostRequiredAsync<ResolveEffectiveSettingsResponseDto, SubmissionOptionsDto>(
            "api/user-browses/download-settings", options, ct);

    public Task<StartUserShareDownloadsResponseDto> StartUserShareDownloadsAsync(
        Guid browseId,
        StartUserShareDownloadsRequestDto request,
        CancellationToken ct = default)
        => PostRequiredAsync<StartUserShareDownloadsResponseDto, StartUserShareDownloadsRequestDto>(
            $"api/user-browses/{browseId}/downloads",
            request,
            ct);

    public async Task<PageDto<ConversationSummaryDto>> GetConversationsAsync(
        bool? unread = null,
        string? cursor = null,
        int limit = ServerProtocol.DefaultPageSize,
        CancellationToken ct = default)
    {
        string url = "api/chat/conversations?limit=" + limit.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + QueryPart("unread", unread?.ToString().ToLowerInvariant())
            + QueryPart("cursor", cursor);
        return await GetRequiredAsync<PageDto<ConversationSummaryDto>>(url, ct);
    }

    public Task<ConversationSummaryDto?> GetConversationAsync(
        Guid conversationId, CancellationToken ct = default)
        => GetOptionalAsync<ConversationSummaryDto>(
            $"api/chat/conversations/{conversationId}", ct);

    public Task<ChatMessageDto> SendPrivateMessageAsync(
        SendPrivateMessageRequestDto request, CancellationToken ct = default)
        => PostRequiredAsync<ChatMessageDto, SendPrivateMessageRequestDto>(
            "api/chat/private-messages", request, ct);

    public Task<ConversationSummaryDto?> GetConversationByPeerAsync(
        string username, CancellationToken ct = default)
        => GetOptionalAsync<ConversationSummaryDto>(
            $"api/chat/conversations/by-peer?username={Uri.EscapeDataString(username)}", ct);

    public Task<ChatMessageDto> SendConversationMessageAsync(
        Guid conversationId, SendChatMessageRequestDto request, CancellationToken ct = default)
        => PostRequiredAsync<ChatMessageDto, SendChatMessageRequestDto>(
            $"api/chat/conversations/{conversationId}/messages", request, ct);

    public Task<PageDto<ChatMessageDto>> GetConversationMessagesAsync(
        Guid conversationId, string? cursor = null, int limit = ServerProtocol.DefaultPageSize, CancellationToken ct = default)
        => GetRequiredAsync<PageDto<ChatMessageDto>>(
            $"api/chat/conversations/{conversationId}/messages?limit={limit}"
            + QueryPart("cursor", cursor), ct);

    public Task<ConversationSummaryDto> MarkConversationReadAsync(
        Guid conversationId, Guid throughMessageId, CancellationToken ct = default)
        => PostRequiredAsync<ConversationSummaryDto, MarkChatReadRequestDto>(
            $"api/chat/conversations/{conversationId}/read",
            new MarkChatReadRequestDto(throughMessageId), ct);

    public Task DeleteConversationAsync(Guid conversationId, CancellationToken ct = default)
        => DeleteRequiredAsync($"api/chat/conversations/{conversationId}", ct);

    public async Task<AvailableRoomPageDto> GetAvailableRoomsAsync(
        ChatRoomKind? kind = null,
        string? cursor = null,
        int limit = ServerProtocol.DefaultPageSize,
        bool refresh = false,
        CancellationToken ct = default)
    {
        string url = $"api/chat/rooms/available?limit={limit}&refresh={refresh.ToString().ToLowerInvariant()}"
            + QueryPart("kind", kind?.ToString())
            + QueryPart("cursor", cursor);
        return await GetRequiredAsync<AvailableRoomPageDto>(url, ct);
    }

    public async Task<PageDto<ChatRoomSummaryDto>> GetRoomsAsync(
        ChatRoomFilter? state = null,
        string? cursor = null,
        int limit = ServerProtocol.DefaultPageSize,
        CancellationToken ct = default)
    {
        string url = $"api/chat/rooms?limit={limit}"
            + QueryPart("state", state?.ToString())
            + QueryPart("cursor", cursor);
        return await GetRequiredAsync<PageDto<ChatRoomSummaryDto>>(url, ct);
    }

    public Task<ChatRoomSummaryDto> JoinRoomAsync(
        string roomName, bool remember = true, CancellationToken ct = default)
        => PostRequiredAsync<ChatRoomSummaryDto, JoinRoomRequestDto>(
            "api/chat/rooms", new JoinRoomRequestDto(roomName, remember), ct);

    public Task<ChatRoomDetailDto?> GetRoomAsync(Guid roomId, CancellationToken ct = default)
        => GetOptionalAsync<ChatRoomDetailDto>($"api/chat/rooms/{roomId}", ct);

    public Task<ChatRoomSummaryDto> LeaveRoomAsync(Guid roomId, CancellationToken ct = default)
        => DeleteRequiredAsync<ChatRoomSummaryDto>($"api/chat/rooms/{roomId}", ct);

    public Task<PageDto<ChatMessageDto>> GetRoomMessagesAsync(
        Guid roomId, string? cursor = null, int limit = ServerProtocol.DefaultPageSize, CancellationToken ct = default)
        => GetRequiredAsync<PageDto<ChatMessageDto>>(
            $"api/chat/rooms/{roomId}/messages?limit={limit}" + QueryPart("cursor", cursor), ct);

    public Task<ChatMessageDto> SendRoomMessageAsync(
        Guid roomId, SendChatMessageRequestDto request, CancellationToken ct = default)
        => PostRequiredAsync<ChatMessageDto, SendChatMessageRequestDto>(
            $"api/chat/rooms/{roomId}/messages", request, ct);

    public Task<ChatRoomSummaryDto> MarkRoomReadAsync(
        Guid roomId, Guid throughMessageId, CancellationToken ct = default)
        => PostRequiredAsync<ChatRoomSummaryDto, MarkChatReadRequestDto>(
            $"api/chat/rooms/{roomId}/read", new MarkChatReadRequestDto(throughMessageId), ct);

    public async Task<RoomMemberPageDto> GetRoomMembersAsync(
        Guid roomId,
        string? cursor = null,
        int limit = ServerProtocol.DefaultPageSize,
        long? revision = null,
        CancellationToken ct = default)
    {
        string url = $"api/chat/rooms/{roomId}/members?limit={limit}"
            + QueryPart("cursor", cursor)
            + QueryPart("revision", revision?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return await GetRequiredAsync<RoomMemberPageDto>(url, ct);
    }

    public Task<ChatRoomDetailDto> AddPrivateRoomMemberAsync(
        Guid roomId, string username, CancellationToken ct = default)
        => PostRequiredAsync<ChatRoomDetailDto, AddRoomMemberRequestDto>(
            $"api/chat/rooms/{roomId}/members", new AddRoomMemberRequestDto(username), ct);

    public Task DeleteRoomHistoryAsync(Guid roomId, CancellationToken ct = default)
        => DeleteRequiredAsync($"api/chat/rooms/{roomId}/history", ct);

    public async Task<PageDto<UserNotificationDto>> GetNotificationsAsync(
        bool? unread = null,
        UserNotificationKind? kind = null,
        string? cursor = null,
        int limit = ServerProtocol.DefaultPageSize,
        CancellationToken ct = default)
    {
        string url = $"api/notifications?limit={limit}"
            + QueryPart("unread", unread?.ToString().ToLowerInvariant())
            + QueryPart("kind", kind?.ToString())
            + QueryPart("cursor", cursor);
        return await GetRequiredAsync<PageDto<UserNotificationDto>>(url, ct);
    }

    public Task<UserNotificationDto?> GetNotificationAsync(Guid id, CancellationToken ct = default)
        => GetOptionalAsync<UserNotificationDto>($"api/notifications/{id}", ct);

    public Task<UserNotificationDto> MarkNotificationReadAsync(Guid id, CancellationToken ct = default)
        => PostWithoutBodyAsync<UserNotificationDto>($"api/notifications/{id}/read", ct);

    public Task<NotificationSummaryDto> MarkNotificationsReadAsync(
        MarkNotificationsReadRequestDto request, CancellationToken ct = default)
        => PostRequiredAsync<NotificationSummaryDto, MarkNotificationsReadRequestDto>(
            "api/notifications/read", request, ct);

    public Task<bool> TryNextCandidateAsync(Guid jobId, CancellationToken ct = default)
        => PostIfFoundAsync($"api/jobs/{jobId}/next-candidate", ct);

    public async Task<bool> TryNextCandidateByDisplayIdAsync(int displayId, Guid? workflowId = null, CancellationToken ct = default)
        => await FindJobIdByDisplayIdAsync(displayId, workflowId, ct) is Guid jobId && await TryNextCandidateAsync(jobId, ct);

    public Task<IReadOnlyList<WishlistDto>> GetWishlistsAsync(CancellationToken ct = default)
        => GetRequiredAsync<IReadOnlyList<WishlistDto>>("api/wishlists", ct);

    public Task<WishlistDto> CreateWishlistAsync(WishlistSettingsDto settings, CancellationToken ct = default)
        => PostRequiredAsync<WishlistDto, WishlistSettingsDto>("api/wishlists", settings, ct);

    public Task<WishlistDto> GetWishlistAsync(Guid wishlistId, CancellationToken ct = default)
        => GetRequiredAsync<WishlistDto>($"api/wishlists/{wishlistId}", ct);

    /// <summary>One item, or one of a source's songs or albums.</summary>
    public Task<WishlistItemDto> GetWishlistItemAsync(Guid itemId, CancellationToken ct = default)
        => GetRequiredAsync<WishlistItemDto>($"api/wishlists/items/{itemId}", ct);

    public Task<WishlistDto> UpdateWishlistAsync(Guid wishlistId, WishlistSettingsDto settings, CancellationToken ct = default)
        => PutRequiredAsync<WishlistDto, WishlistSettingsDto>($"api/wishlists/{wishlistId}", settings, ct);

    public Task<WishlistDto> UpdateWishlistNotesAsync(Guid wishlistId, string notes, CancellationToken ct = default)
        => PutRequiredAsync<WishlistDto, WishlistNotesRequestDto>($"api/wishlists/{wishlistId}/notes", new(notes), ct);

    public Task DeleteWishlistAsync(Guid wishlistId, CancellationToken ct = default)
        => DeleteRequiredAsync($"api/wishlists/{wishlistId}", ct);

    /// <summary>Checks every item of a wishlist that is still wanted now.</summary>
    public Task<RunWishlistResponseDto> RunWishlistAsync(Guid wishlistId, CancellationToken ct = default)
        => PostWithoutBodyAsync<RunWishlistResponseDto>($"api/wishlists/{wishlistId}/run", ct);

    /// <summary>The wishlist was looked at: what it found is no longer counted as new.</summary>
    public async Task MarkWishlistSeenAsync(Guid wishlistId, CancellationToken ct = default)
    {
        using var response = await http.PostAsync($"api/wishlists/{wishlistId}/seen", content: null, ct);
        await EnsureSuccessAsync(response, ct);
    }

    public Task<IReadOnlyList<WishlistItemDto>> GetWishlistItemsAsync(Guid wishlistId, CancellationToken ct = default)
        => GetRequiredAsync<IReadOnlyList<WishlistItemDto>>($"api/wishlists/{wishlistId}/items", ct);

    /// <summary>The songs and albums of a source item.</summary>
    public Task<IReadOnlyList<WishlistItemDto>> GetWishlistItemMembersAsync(Guid itemId, CancellationToken ct = default)
        => GetRequiredAsync<IReadOnlyList<WishlistItemDto>>($"api/wishlists/items/{itemId}/members", ct);

    /// <summary>The rows of a preview of a source item that it excludes, as saving it with <paramref name="newOnly"/> would have it. Null as its next read would. Without an item, of one still to be added.</summary>
    public Task<IReadOnlyList<string>> GetWishlistItemExcludedPreviewRowsAsync(Guid? itemId, Guid previewId, long revision, bool? newOnly = null, CancellationToken ct = default)
        => GetRequiredAsync<IReadOnlyList<string>>($"api/wishlists/previews/{previewId}/excluded?revision={revision}{(itemId is { } item ? $"&itemId={item}" : "")}{(newOnly is { } set ? $"&newOnly={(set ? "true" : "false")}" : "")}", ct);

    /// <summary>Excludes one of a source's songs or albums, or wants it again.</summary>
    public Task<WishlistItemDto> SetWishlistItemExcludedAsync(Guid itemId, bool excluded, CancellationToken ct = default)
        => PostWithoutBodyAsync<WishlistItemDto>($"api/wishlists/items/{itemId}/{(excluded ? "exclude" : "include")}", ct);

    /// <param name="review">For a source: the item excludes what this choice in a preview of it leaves out.</param>
    /// <param name="newOnly">For a source: only what later reads find new is wanted.</param>
    public Task<WishlistItemDto> AddWishlistItemAsync(Guid wishlistId, WishlistItemRequestDto item, CancellationToken ct = default,
        WishlistReviewDto? review = null, bool newOnly = false)
        => PostRequiredAsync<WishlistItemDto, SaveWishlistItemRequestDto>($"api/wishlists/{wishlistId}/items", new(item, review, newOnly), ct);

    /// <param name="review">For a source: the item excludes exactly what this choice in a preview of it leaves out.</param>
    /// <param name="newOnly">For a source: only what later reads find new is wanted, or no longer only that. Null as it is.</param>
    public Task<WishlistItemDto> UpdateWishlistItemAsync(Guid itemId, WishlistItemRequestDto item, CancellationToken ct = default,
        WishlistReviewDto? review = null, bool? newOnly = null)
        => PutRequiredAsync<WishlistItemDto, SaveWishlistItemRequestDto>($"api/wishlists/items/{itemId}", new(item, review, newOnly), ct);

    public Task<WishlistItemDto> MoveWishlistItemAsync(Guid itemId, Guid wishlistId, CancellationToken ct = default)
        => PostRequiredAsync<WishlistItemDto, MoveWishlistItemRequestDto>($"api/wishlists/items/{itemId}/move", new(wishlistId), ct);

    public Task DeleteWishlistItemAsync(Guid itemId, CancellationToken ct = default)
        => DeleteRequiredAsync($"api/wishlists/items/{itemId}", ct);

    public Task<RunWishlistResponseDto> RunWishlistItemAsync(Guid itemId, CancellationToken ct = default)
        => PostWithoutBodyAsync<RunWishlistResponseDto>($"api/wishlists/items/{itemId}/run", ct);

    /// <summary>Forgets an automatic download that fetched the wrong thing, then searches for it again or gives it up.</summary>
    public Task<WrongDownloadResponseDto> MarkWrongDownloadAsync(Guid jobId, WrongDownloadRequestDto request, CancellationToken ct = default)
        => PostRequiredAsync<WrongDownloadResponseDto, WrongDownloadRequestDto>($"api/jobs/{jobId}/wrong-download", request, ct);

    private async Task<TResponse> PutRequiredAsync<TResponse, TRequest>(string url, TRequest request, CancellationToken ct)
    {
        using var response = await http.PutAsJsonAsync(url, request, jsonOptions, ct);
        await EnsureSuccessAsync(response, ct);
        return await ReadRequiredAsync<TResponse>(response, ct);
    }

    private Task<JobSummaryDto> PostJobAsync<TRequest>(string url, TRequest request, CancellationToken ct)
        => PostRequiredAsync<JobSummaryDto, TRequest>(url, request, ct);

    private Task<JobSummaryDto?> PostOptionalSummaryAsync<T>(string url, T request, CancellationToken ct)
        => PostOptionalAsync<JobSummaryDto, T>(url, request, ct);

    private async Task<TResponse?> PostOptionalAsync<TResponse, TRequest>(string url, TRequest request, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(url, request, jsonOptions, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return default;
        await EnsureSuccessAsync(response, ct);
        return await ReadRequiredAsync<TResponse>(response, ct);
    }

    private async Task<TResponse> PostRequiredAsync<TResponse, TRequest>(string url, TRequest request, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(url, request, jsonOptions, ct);
        await EnsureSuccessAsync(response, ct);
        return await ReadRequiredAsync<TResponse>(response, ct);
    }

    private async Task<TResponse> PostWithoutBodyAsync<TResponse>(string url, CancellationToken ct)
    {
        using var response = await http.PostAsync(url, content: null, ct);
        await EnsureSuccessAsync(response, ct);
        return await ReadRequiredAsync<TResponse>(response, ct);
    }

    private async Task<T> GetRequiredAsync<T>(string url, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, ct);
        await EnsureSuccessAsync(response, ct);
        return await ReadRequiredAsync<T>(response, ct);
    }

    private async Task<T?> GetOptionalAsync<T>(string url, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return default;
        await EnsureSuccessAsync(response, ct);
        return await ReadRequiredAsync<T>(response, ct);
    }

    private async Task<bool> PostIfFoundAsync(string url, CancellationToken ct)
    {
        using var response = await http.PostAsync(url, content: null, ct);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict)
            return false;
        await EnsureSuccessAsync(response, ct);
        return true;
    }

    private async Task DeleteRequiredAsync(string url, CancellationToken ct)
    {
        using var response = await http.DeleteAsync(url, ct);
        await EnsureSuccessAsync(response, ct);
    }

    private async Task<T> DeleteRequiredAsync<T>(string url, CancellationToken ct)
    {
        using var response = await http.DeleteAsync(url, ct);
        await EnsureSuccessAsync(response, ct);
        return await ReadRequiredAsync<T>(response, ct);
    }

    private async Task<T> ReadRequiredAsync<T>(HttpResponseMessage response, CancellationToken ct)
        => await response.Content.ReadFromJsonAsync<T>(jsonOptions, ct)
            ?? throw new InvalidOperationException($"Server returned an empty {typeof(T).Name} response.");

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;

        var body = await response.Content.ReadAsStringAsync(ct);
        ApiErrorDto? error = TryReadApiError(body);
        string detail = error?.Error ?? body;
        throw new SockseekApiRequestException(
            response.StatusCode,
            error?.Code,
            $"Server request failed with {(int)response.StatusCode} {response.ReasonPhrase}: {detail}");
    }

    private static ApiErrorDto? TryReadApiError(string body)
    {
        try
        {
            return JsonSerializer.Deserialize<ApiErrorDto>(
                body,
                SockseekApiJson.CreateSerializerOptions());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string OptionQueryParts(SearchViewGroupOptionQuery? query)
        => QueryPart("filterText", query?.FilterText) + QueryPart("previousTo", query?.PreviousTo) + QueryPart("nextTo", query?.NextTo);

    private static string QueryPart(string name, string? value)
        => string.IsNullOrEmpty(value) ? "" : $"&{Uri.EscapeDataString(name)}={Uri.EscapeDataString(value)}";

    private static bool IsActiveLifecycle(JobLifecycleState state)
        => state != JobLifecycleState.Terminal;

    private static string UserBrowseStateWire(UserBrowseState state)
        => state switch
        {
            UserBrowseState.Queued => "queued",
            UserBrowseState.Running => "running",
            UserBrowseState.Complete => "complete",
            UserBrowseState.Failed => "failed",
            UserBrowseState.Cancelled => "cancelled",
            _ => throw new ArgumentOutOfRangeException(nameof(state)),
        };
}
