using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using Sockseek.Api;
using Sockseek.Core;
using Sockseek.Server.Authentication;

namespace Sockseek.Server;

/// <summary>
/// The OpenAPI document generated into docs/openapi.json. Schemas, their descriptions and
/// what is required come from the contract types and their doc comments; endpoints name and
/// summarize themselves, and query and path parameters are described here.
/// </summary>
internal static class ApiDocument
{
    /// <summary>By parameter name, or by operation and parameter name where one operation means something of its own.</summary>
    private static readonly Dictionary<string, string> Parameters = new(StringComparer.Ordinal)
    {
        // Paging.
        ["cursor"] = "The nextCursor of the previous page, to read the next one. Keep every other parameter the same.",
        ["limit"] = "The most items to return.",
        ["offset"] = "How many suggestions to skip, from the previous page's nextOffset.",
        // What a request is about.
        ["jobId"] = "The job's ID.",
        ["workflowId"] = "The workflow's ID.",
        ["submissionId"] = "The submission's ID.",
        ["transferId"] = "The transfer's ID.",
        ["previewId"] = "The job preview's ID.",
        ["viewId"] = "The search view's ID.",
        ["browseId"] = "The user browse's ID.",
        ["wishlistId"] = "The wishlist's ID.",
        ["itemId"] = "The wishlist item's ID.",
        ["conversationId"] = "The conversation's ID.",
        ["roomId"] = "The room's ID in this API, not its name.",
        ["notificationId"] = "The notification's ID.",
        ["scanId"] = "The share scan's ID.",
        ["generationId"] = "The share catalog's generation, from the sharing status. A finished scan publishes a new one.",
        ["directoryId"] = "The folder's ID within this browse or catalog.",
        ["id"] = "The API key's ID.",
        ["username"] = "The exact Soulseek username, including letter case.",
        ["displayId"] = "The job's number within its workflow, as the CLI prints it.",
        ["revision"] = "The view revision to read. Left out, the latest one is read; send it with a cursor.",
        ["groupRef"] = "The group's ref from the same revision's page of groups.",
        ["directoryRef"] = "The folder's ref from the same revision's page of folders.",
        // Jobs.
        ["listJobs.lifecycleState"] = "Only jobs in this state.",
        ["listJobs.terminalOutcome"] = "Only jobs that ended this way.",
        ["listJobs.kind"] = "Only jobs of this kind.",
        ["listJobs.workflowId"] = "Only jobs of this workflow.",
        ["listJobs.parentJobId"] = "Only the direct children of this job.",
        ["listJobs.submissionId"] = "Only jobs of this submission.",
        ["listJobs.includeAll"] = "Also list jobs that belong to another job. Left out, only the jobs at the top are listed, unless parentJobId is given.",
        ["listJobs.newestFirst"] = "List the newest jobs first instead of the oldest.",
        ["listJobs.excludeExtractResults"] = "Leave out the job an Extract job led to, which its own row already stands for.",
        ["listJobs.excludeKinds"] = "Leave out jobs of these kinds. Repeat the parameter for more than one.",
        ["getJob.waitForCompletion"] = "Answer once the job has ended or awaits a selection, or after 30 seconds.",
        ["getJobPreview.waitForCompletion"] = "Answer once planning has completed, or after 30 seconds.",
        ["extractAgain"] = "Read the source again instead of using what it held the first time.",
        ["memberJobId"] = "Retry only this member of the folder. Left out, every missing member is retried.",
        ["attemptNumber"] = "The attempt to list the files of. Left out, the accepted one.",
        ["afterOrdinal"] = "The nextOrdinal of the previous page.",
        ["parentRef"] = "List the children of this node. Left out, the roots are listed.",
        // Transfers.
        ["listTransfers.jobId"] = "Only transfers of this job. For an album or folder job, the files it downloaded.",
        ["listTransfers.workflowId"] = "Only transfers of this workflow.",
        ["listTransfers.direction"] = "Only downloads, or only uploads.",
        ["listTransfers.phase"] = "Only transfers in this phase. Repeat the parameter for more than one.",
        ["listTransfers.terminalOutcome"] = "Only transfers that ended this way.",
        ["listTransfers.username"] = "Only transfers with this peer, by exact username.",
        ["listTransfers.groupRef"] = "Only transfers of this group, from a transfer's groupRef.",
        ["includeRemoved"] = "Also list transfers that were removed from the listings.",
        ["filterText"] = "Only entries whose username or path contains this text, ignoring letter case.",
        ["range"] = "24h, 7d, 30d, 90d, 1y or all.",
        // Search views.
        ["sortOrder"] = "How to order the rows. Left out, the view's own order.",
        ["firstWithFile"] = "The ref of a file whose folder to list before the others.",
        ["includeFiles"] = "false leaves out each folder's initialFiles, for a much smaller answer.",
        ["previousTo"] = "Read only the option before this one, by its ref.",
        ["nextTo"] = "Read only the option after this one, by its ref.",
        ["afterRevision"] = "The revision the client has. A newer one is reported as new.",
        ["waitForChange"] = "Wait up to a second for a newer revision before answering.",
        // Suggestions.
        ["listSearchCompletions.kind"] = "What to suggest.",
        ["q"] = "The search text. With artist given, only the title.",
        ["artist"] = "The artist's name, when it was entered apart from the title.",
        ["getSearchCompletionArtistPicture.artist"] = "The artist's MusicBrainz ID.",
        ["album"] = "The album's MusicBrainz ID, from its suggestion.",
        ["title"] = "The album's title, to look its cover up by.",
        ["deezer"] = "The Deezer ID from the suggestion.",
        ["archive"] = "The Cover Art Archive image from the suggestion.",
        // Users and their shares.
        ["getUserProfile.refresh"] = "Ask the peer again instead of answering with a recent profile.",
        ["partial"] = "Answer with the server's statistics when the peer is slow to answer.",
        ["parentId"] = "List the folders in this folder. Left out, the top folders are listed.",
        ["recursive"] = "List every folder below parentId, not only the direct ones.",
        ["query"] = "Only entries whose path contains this text, ignoring letter case.",
        ["fileName"] = "The file's name, which tells a CSV from a list.",
        // Chat and notifications.
        ["unread"] = "Only entries that are unread, or only those that are read.",
        ["state"] = "Only rooms in this state.",
        ["listAvailableChatRooms.kind"] = "Only rooms of this kind.",
        ["listAvailableChatRooms.refresh"] = "Ask the server for its rooms again instead of using the last list.",
        ["listNotifications.kind"] = "Only notifications of this kind.",
        // Wishlists and live state.
        ["addWishlistItem.itemId"] = "The ID the new item gets. Left out, the daemon chooses one.",
        ["addWishlistItem.search"] = "false leaves the item for the next check instead of searching for it at once.",
        ["listWishlistItemExcludedRows.itemId"] = "Left out for an item still to be added.",
        ["listWishlistItemExcludedRows.newOnly"] = "As the item would exclude them when saved with this newOnly. Left out, as its next read would.",
        ["detail"] = "Overview carries the jobs at the top and totals; Full also every live job and transfer.",
    };

    /// <summary>
    /// What other programs can rely on: these break only in a new major version
    /// (docs/pages/reference/api.md). Every other endpoint is marked experimental. Add one here
    /// once other programs need it and it is ready to be kept; it cannot be taken back.
    /// </summary>
    private static readonly HashSet<string> StableOperations =
    [
        "getServerInfo", "getServerStatus", "listProfiles",
        "submitJob", "getJob", "listJobs", "cancelJob", "cancelAllJobs", "downloadJobResults", "deleteSubmission",
        "openSearchView", "getSearchView", "getSearchViewUpdates", "releaseSearchView",
        "listSearchViewFiles", "listSearchViewDirectories", "listSearchViewDirectoryFiles", "retrieveSearchViewDirectory",
        "listTransfers", "getTransfer", "cancelTransfer", "retryTransfer", "removeTransfer", "removeTransfers",
        "getSharingStatus", "startShareScan",
    ];

    /// <summary>What stable endpoints do not promise: fields and kinds by schema, and parameters by operation.</summary>
    private static readonly Dictionary<string, string[]> ExperimentalFields = new()
    {
        // Requests.
        ["SubmissionOptionsDto"] = ["profileContext"],
        ["JobDraftDto"] = ["SongGroups", "AlbumGroups"],
        ["JobDraftDtoExtractJobDraftDto"] = ["artifactId", "resultDownloadBehavior"],
        ["JobDraftDtoSongJobDraftDto"] = ["downloadBehavior"],
        ["JobDraftDtoAlbumJobDraftDto"] = ["downloadBehavior"],
        ["JobDraftDtoTrackSearchJobDraftDto"] = ["groupResults", "includeFullResults"],
        ["JobDraftDtoAlbumSearchJobDraftDto"] = ["groupResults"],
        ["JobDraftDtoRemoteDirectoryJobDraftDto"] = ["plan"],
        ["JobResultSelectionDto"] = ["requestedMode"],
        ["DownloadSettingsPatchDto"] = ["skip", "preprocess", "extraction", "spotify", "youTube", "ytDlp", "csv", "bandcamp", "soundCloud"],
        ["SearchSettingsPatchDto"] =
        [
            "groupResults", "minGroupShares", "clearMinGroupShares", "groupLengthTol", "relax", "fallbackLevel", "maxFallbackAttempts",
            "fastSearch", "fastSearchDelay", "fastSearchMinUpSpeed", "downrankOn", "ignoreOn",
            "noRemoveSpecialChars", "removeSingleCharSearchTerms", "noBrowseFolder", "preferCommonTrackCount",
        ],
        ["OutputSettingsPatchDto"] = ["parentDir", "writeIndex", "clearWriteIndex", "indexFilePath", "onComplete"],
        ["TransferSettingsPatchDto"] = ["unknownErrorRetries", "albumTrackCountMaxRetries"],
        ["CreateSearchViewRequestDto"] = ["refinementSettings", "filterText", "sortOrder", "profileNames", "keepVisibleFiles"],
        ["RemoveTransfersRequestDto"] = ["groupRef"],
        ["listJobs"] = ["excludeExtractResults", "excludeKinds"],
        ["listTransfers"] = ["groupRef"],
        ["listSearchViewFiles"] = ["sortOrder"],
        ["listSearchViewDirectories"] = ["sortOrder", "firstWithFile"],
        // Jobs.
        ["JobDetailDto"] = ["payload", "sourceJobAvailable", "repeatOptions", "wishlistItem"],
        ["JobSummaryDto"] = ["stats"],
        ["JobDisplayFieldsDto"] = ["appliedProfiles", "role", "searchDefaultProjection", "searchGroupResults", "sourceDetail", "sourceArtist"],
        ["JobLifecycleFieldsDto"] = ["activityPhase", "activityUntilUtc", "hasFailureDetail", "cancellationSource", "canTryNext"],
        ["JobDiscoveryFieldsDto"] = ["resultsRemoved"],
        // Search results.
        ["SearchViewSummaryDto"] = ["sourceRevision", "consumedSequence", "retentionState", "counters", "sortOrder", "filterText"],
        ["SearchViewRevisionDto"] = ["sourceRevision", "consumedSequence", "retentionState", "counters"],
        ["SearchViewFileDto"] = ["preferenceTier", "necessaryRejection", "satisfiedPreferredConditions", "unsatisfiedPreferredConditions"],
        ["SearchViewDirectoryDto"] = ["preferenceTier", "satisfiedPreferredConditions", "bestChild", "hasFilteredFiles"],
        ["SearchViewDirectoryFileDto"] = ["deepestFilteredFolder"],
        ["SearchViewDirectoryFilePageDto"] = ["partialSubfolders"],
        ["SearchViewDirectoryFilePreviewDto"] = ["partialSubfolders"],
        // Transfers.
        ["TransferIdentityFieldsDto"] = ["candidateKey", "groupRef", "groupDisplayPath", "groupRelativePath", "groupKind", "fallback"],
        ["TransferStatusFieldsDto"] = ["cancellationSource", "canTryNext"],
        ["TransferTimelinePageDto"] = ["retainedCoverage", "readPosition"],
        ["TransferDetailDto"] = ["queueEstimate", "latestAttempt"],
        // The daemon.
        ["ServerInfoDto"] = ["liveProtocolVersion"],
        ["ServerStatusDto"] = ["totalWorkflowCount", "activeWorkflowCount", "configuration", "profile"],
        ["ProfileSummaryDto"] = ["condition", "hasEngineSettings", "hasDownloadSettings", "hasInputSettings", "input", "inputType", "detectedInputType"],
        ["SharingStateDto"] = ["uploadBlockedUsernameCount", "uploadBlockedIpAddressCount"],
        ["ShareCatalogStateDto"] = ["generationId", "browseAvailable", "browseArtifactBytes"],
        ["ShareScanStateDto"] = ["revision", "phase", "errorSamples", "canCancel"],
    };

    private static void MarkExperimental(OpenApiDocument document)
    {
        const string Notice = "Experimental: may change in any release.";
        static string Mark(string? description) => string.IsNullOrEmpty(description) ? Notice : $"{Notice} {description}";
        // CI's compatibility check leaves out what has this level.
        const string Level = "x-stability-level";
        JsonNodeExtension alpha = new("alpha");

        var unknown = StableOperations.Concat(ExperimentalFields.SelectMany(entry => entry.Value.Select(field => $"{entry.Key}.{field}"))).ToHashSet();
        var operations = document.Paths.Values.SelectMany(path => path.Operations ?? []).Select(entry => entry.Value).ToArray();
        foreach (var operation in operations)
        {
            string id = operation.OperationId!;
            foreach (var parameter in (operation.Parameters ?? []).OfType<OpenApiParameter>().Where(parameter => unknown.Remove($"{id}.{parameter.Name}")))
            {
                parameter.Description = Mark(parameter.Description);
                parameter.AddExtension(Level, alpha);
            }
            if (StableOperations.Contains(id))
            {
                unknown.Remove(id);
                continue;
            }
            operation.Description = Mark(operation.Description);
            operation.AddExtension(Level, alpha);
        }
        foreach (var tag in document.Tags ?? new HashSet<OpenApiTag>())
            if (!operations.Any(operation => StableOperations.Contains(operation.OperationId!) && operation.Tags?.Any(used => used.Name == tag.Name) == true))
                tag.Description = Mark(tag.Description);
        foreach (var (name, schema) in document.Components?.Schemas ?? new Dictionary<string, IOpenApiSchema>())
        {
            foreach (var (field, property) in schema.Properties ?? new Dictionary<string, IOpenApiSchema>())
                if (unknown.Remove($"{name}.{field}")) MarkSchema(property);
            foreach (var (kind, target) in schema.Discriminator?.Mapping ?? new Dictionary<string, OpenApiSchemaReference>())
                if (unknown.Remove($"{name}.{kind}"))
                    MarkSchema(schema.AnyOf!.OfType<OpenApiSchemaReference>().Single(entry => entry.Reference.Id == target.Reference.Id));
        }
        void MarkSchema(IOpenApiSchema schema)
        {
            schema.Description = Mark(schema.Description);
            // A reference carries its own label; the type it points at may be used elsewhere.
            if (schema is OpenApiSchemaReference reference)
                (reference.Reference.Extensions ??= new Dictionary<string, IOpenApiExtension>())[Level] = alpha;
            else
                ((OpenApiSchema)schema).AddExtension(Level, alpha);
        }
        if (unknown.Count > 0)
            throw new InvalidOperationException($"The API has no {string.Join(", ", unknown)}.");
    }

    public static void Configure(OpenApiOptions options)
    {
        options.AddAuthenticationContract();
        // With this generator version, reference extraction collapses these
        // nested target/plan schemas to empty components despite populated
        // serializer metadata. Inline their uses and emit explicit canonical
        // components below; both still derive from the DTOs, not hand-written
        // property lists. OpenApiContractTests guards the emitted properties.
        options.CreateSchemaReferenceId = type =>
            type.Type == typeof(PeerFileTargetDto) || type.Type == typeof(DirectoryTransferPlanDto)
                ? null
                : OpenApiOptions.CreateDefaultSchemaReferenceId(type);
        options.AddOperationTransformer((operation, _, _) =>
        {
            foreach (var parameter in (operation.Parameters ?? []).OfType<OpenApiParameter>())
            {
                parameter.Description = Parameters.GetValueOrDefault($"{operation.OperationId}.{parameter.Name}")
                    ?? Parameters.GetValueOrDefault(parameter.Name!);
                // A list that is left out binds as an empty one.
                if (parameter.In == ParameterLocation.Query && parameter.Schema?.Type == JsonSchemaType.Array)
                    parameter.Required = false;
            }
            return Task.CompletedTask;
        });
        // Every error answers with ApiErrorDto (see the error middleware in ServerHost).
        options.AddOperationTransformer((operation, context, _) =>
        {
            foreach (var (status, response) in operation.Responses ?? [])
                if (status[0] is '4' or '5' && response is OpenApiResponse { Content: null or { Count: 0 } } bare)
                    bare.Content = new Dictionary<string, IOpenApiMediaType>
                    {
                        ["application/json"] = new OpenApiMediaType { Schema = new OpenApiSchemaReference(nameof(ApiErrorDto), context.Document) },
                    };
            return Task.CompletedTask;
        });
        options.AddSchemaTransformer(async (schema, context, cancellationToken) =>
        {
            if (context.JsonTypeInfo.Type == typeof(ApiErrorDto)
                && schema.Properties?.TryGetValue("code", out IOpenApiSchema? code) == true && code is OpenApiSchema codeSchema)
                codeSchema.Description = "One of: " + string.Join(", ", ApiErrorCodes.All) + ". New codes may be added.";
            if ((Nullable.GetUnderlyingType(context.JsonTypeInfo.Type) ?? context.JsonTypeInfo.Type) is { IsEnum: true } type)
                schema.Description = DescribeMembers(type, schema.Description);
            // The daemon refuses unknown fields in a request, but a later version may add
            // fields to an answer, which a client must not refuse.
            schema.AdditionalPropertiesAllowed = true;
            // Constructor parameters are not necessarily present on the wire:
            // the shared serializer omits nulls. Derive optionality from the
            // same metadata instead of maintaining per-DTO field lists.
            foreach (var property in context.JsonTypeInfo.Properties)
            {
                JsonIgnoreCondition condition = property.AttributeProvider?
                    .GetCustomAttributes(typeof(JsonIgnoreAttribute), inherit: true)
                    .OfType<JsonIgnoreAttribute>().FirstOrDefault()?.Condition
                    ?? context.JsonTypeInfo.Options.DefaultIgnoreCondition;
                if (!property.IsRequired
                    && condition is JsonIgnoreCondition.WhenWritingNull or JsonIgnoreCondition.WhenWritingDefault
                    && (Nullable.GetUnderlyingType(property.PropertyType) is not null || property.IsGetNullable))
                    schema.Required?.Remove(property.Name);
            }
            if (context.JsonTypeInfo.Type == typeof(StateDeltaDto))
            {
                schema.Required?.Remove("daemon");
                if (schema.Properties?.TryGetValue("daemon", out IOpenApiSchema? daemon) == true
                    && daemon is OpenApiSchema daemonSchema)
                {
                    daemonSchema.Type = (daemonSchema.Type ?? JsonSchemaType.Object)
                        | JsonSchemaType.Null;
                }
                // Reuse the canonical resource schema: generating it inline
                // here loses nested nullable/omitted failure metadata.
                schema.Required?.Remove("userBrowse");
                if (schema.Properties is { } properties)
                {
                    properties["userBrowse"] = new OpenApiSchema
                    {
                        AnyOf = [new OpenApiSchemaReference(nameof(UserBrowseDto)),
                            new OpenApiSchema { Type = JsonSchemaType.Null }],
                    };
                }
            }
            else if (context.JsonTypeInfo.Type == typeof(LiveProtocolContractVersion))
            {
                schema.Enum = [JsonValue.Create(LiveProtocol.Version)];
            }
            else if (context.JsonTypeInfo.Type == typeof(ChatLiveMessageTailSize))
            {
                schema.Enum = [JsonValue.Create(ChatProtocol.LiveMessageTailSize)];
            }
        });
        options.AddDocumentTransformer(async (document, context, cancellationToken) =>
        {
            document.Info = new()
            {
                Title = "Sockseek daemon API",
                Version = ProductVersion.Release,
                Description = "HTTP API for the Sockseek daemon. Endpoints and fields marked experimental may change in any release. For the others, breaking changes only come with a new major version."
            };
            if (document.Tags?.FirstOrDefault(tag => tag.Name == "Workflows") is { } workflows)
                workflows.Description = "A workflow groups the submissions and follow-up work of one client session, such as one CLI run.";
            MarkExperimental(document);

            Type[] supplementalContractTypes =
            [
                typeof(PeerFileTargetDto),
                typeof(DirectoryTransferPlanDto),
                typeof(LiveProtocolContractVersion),
                typeof(ChatLiveMessageTailSize),
                typeof(LiveClientInvocation),
                typeof(LiveServerMessage),
                typeof(StateUpdateBatchDto),
                typeof(StateDeltaDto),
                typeof(UserBrowseDto),
                typeof(JobDeltaDto),
                typeof(TransferDeltaDto),
                typeof(TransferTimelineUpdateDto),
                typeof(TransferTimelineScopeDto),
                typeof(JobObservationUpdateDto),
                typeof(ChatTargetDeltaDto),
                typeof(ActivityEventDto),
                typeof(ActivityPayloadDto),
                typeof(JobStatusActivityDto),
                typeof(JobMessageActivityDto),
                typeof(WorkflowMessageActivityDto),
                typeof(DiagnosticActivityDto),
                typeof(ExtractionStartedActivityDto),
                typeof(DownloadAttemptFailedActivityDto),
                typeof(TrackBatchResolvedActivityDto),
                typeof(SessionChangedActivityDto),
            ];
            foreach (Type contractType in supplementalContractTypes)
            {
                var schema = await context.GetOrCreateSchemaAsync(
                    contractType,
                    parameterDescription: null,
                    cancellationToken);
                document.AddComponent(contractType.Name, schema);
            }

            // The .NET OpenAPI generator names polymorphic derived schemas in
            // discriminator mappings as <base><derived>. These SignalR-only
            // types are not otherwise reachable from HTTP endpoints, so add
            // the mapped component names explicitly as well.
            foreach (Type payloadType in supplementalContractTypes.Where(type => type.IsSubclassOf(typeof(ActivityPayloadDto))))
            {
                var schema = await context.GetOrCreateSchemaAsync(
                    payloadType,
                    parameterDescription: null,
                    cancellationToken);
                document.AddComponent(
                    $"{nameof(ActivityPayloadDto)}{payloadType.Name}",
                    schema);
            }

            // Doc comments keep the source's line breaks.
            foreach (var schema in (document.Components?.Schemas ?? new Dictionary<string, IOpenApiSchema>()).Values)
            {
                Unwrap(schema);
                foreach (var property in schema.Properties?.Values ?? []) Unwrap(property);
            }
        });
    }

    /// <summary>Adds what each value means: the generator only reads the comment on the enum itself.</summary>
    private static string? DescribeMembers(Type type, string? description)
    {
        var meanings = Enum.GetNames(type)
            .Select(name => (name, text: Comments.Value.GetValueOrDefault($"F:{type.FullName}.{name}")))
            .Where(member => member.text is not null).Select(member => $"{member.name}: {member.text}");
        return string.Join(' ', new[] { description }.Concat(meanings)) is { Length: > 0 } text ? text.Trim() : null;
    }

    private static readonly Lazy<Dictionary<string, string>> Comments = new(() =>
    {
        using var file = typeof(ApiDocument).Assembly.GetManifestResourceStream("Sockseek.Api.xml")!;
        return XDocument.Load(file).Descendants("member")
            .Where(member => member.Element("summary") is not null)
            .ToDictionary(member => member.Attribute("name")!.Value, member => member.Element("summary")!.Value.Trim());
    });

    private static void Unwrap(IOpenApiSchema schema)
    {
        if (schema.Description is { } text) schema.Description = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}
