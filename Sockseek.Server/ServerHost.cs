using System.Reflection;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using Sockseek.Api;
using Sockseek.Core;
using Sockseek.Core.Diagnostics;
using Sockseek.Core.Settings;
using Sockseek.Server.Persistence;
using Sockseek.Server.PeerBrowsing;
using Sockseek.Server.UserProfiles;
using Sockseek.Server.Planning;
using Sockseek.Server.Authentication;

namespace Sockseek.Server;

public static class ServerHost
{
    internal static bool IsOpenApiGeneration => Assembly.GetEntryAssembly()?.GetName().Name?
        .Contains("getdocument", StringComparison.OrdinalIgnoreCase) == true;

    public static WebApplication Build(string[] args, ServerOptions options, string? url = null, bool logToConsole = true,
        Action<IServiceCollection>? configureServices = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
        });
        bool isOpenApiGeneration = IsOpenApiGeneration;
        EngineSettings loggingSettings = options.Engine;
        builder.Logging.ClearProviders();
        // Keep the factory permissive so each provider can enforce its own
        // level. In particular, the Debug file must remain independent of the
        // configured console level.
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        builder.Logging.AddProvider(new CompactTextLoggerProvider(
            record => Console.WriteLine(CompactLogFormatter.Format(
                record,
                includeTimestamp: true,
                includeInformationLevel: true,
                includeSource: loggingSettings.LogLevel <= LogLevel.Debug)),
            isOpenApiGeneration || !logToConsole ? LogLevel.None : loggingSettings.LogLevel));
        if (!isOpenApiGeneration && !string.IsNullOrWhiteSpace(loggingSettings.LogFilePath))
            builder.Logging.AddProvider(new CompactFileLoggerProvider(
                loggingSettings.LogFilePath,
                LogLevel.Debug));
        builder.Services.Configure<ConsoleLifetimeOptions>(lifetime => lifetime.SuppressStatusMessages = true);
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Logging.AddFilter(typeof(ApiKeyAuthenticationHandler).FullName, LogLevel.Information);

        if (!string.IsNullOrWhiteSpace(url))
            builder.WebHost.UseUrls(url);

        builder.Services.AddSingleton<IOptions<ServerOptions>>(Options.Create(options));

        builder.Services.AddOptions<HostOptions>()
            .Configure<IOptions<ServerOptions>>((host, server) =>
            {
                if (server.Value.ShutdownTimeout <= TimeSpan.Zero)
                    throw new ArgumentOutOfRangeException(
                        nameof(ServerOptions.ShutdownTimeout));
                host.ShutdownTimeout = server.Value.ShutdownTimeout;
            });

        builder.Services.Configure<JsonOptions>(jsonOptions =>
        {
            jsonOptions.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
            // Numbers are numbers: the published schema says "integer", not "integer or string".
            jsonOptions.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
            SockseekApiJson.ConfigureSerializerOptions(jsonOptions.SerializerOptions);
        });
        // A request that cannot be bound says which parameter or JSON path is wrong.
        builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
        // Search View pages can contain many repeated directory/file fields.
        // Compress public JSON on the wire without changing the paged contract.
        builder.Services.AddResponseCompression(compression =>
        {
            compression.EnableForHttps = true;
            compression.MimeTypes = ["application/json"];
            compression.Providers.Add<BrotliCompressionProvider>();
            compression.Providers.Add<GzipCompressionProvider>();
        });
        builder.Services.Configure<BrotliCompressionProviderOptions>(options =>
            options.Level = CompressionLevel.Fastest);
        builder.Services.Configure<GzipCompressionProviderOptions>(options =>
            options.Level = CompressionLevel.Fastest);

        builder.Services.AddSignalR(options =>
            // A legitimate fetched extent can contain thousands of row IDs
            // and revisions. Response work is scoped by the requested extent.
            options.MaximumReceiveMessageSize = null)
            .AddJsonProtocol();
        // Both transports use the public HTTP JSON rules and one metadata cache.
        builder.Services.AddOptions<JsonHubProtocolOptions>()
            .Configure<IOptions<JsonOptions>>((hub, http) =>
                hub.PayloadSerializerOptions = http.Value.SerializerOptions);
        builder.Services.AddOpenApi(options =>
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
                    : Microsoft.AspNetCore.OpenApi.OpenApiOptions.CreateDefaultSchemaReferenceId(type);
            options.AddSchemaTransformer(async (schema, context, cancellationToken) =>
            {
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
                if (context.JsonTypeInfo.Type == typeof(PeerFileTargetDto)
                    && schema.Properties is { } targetProperties)
                {
                    var attributes = await context.GetOrCreateSchemaAsync(
                        typeof(IReadOnlyList<FileAttributeDto>), null, cancellationToken);
                    targetProperties["attributes"] = new OpenApiSchema
                    {
                        AnyOf = [attributes, new OpenApiSchema { Type = JsonSchemaType.Null }],
                    };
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
                    Description = "HTTP API for the Sockseek daemon."
                };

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
            });
        });
        builder.Services.AddSingleton<PersistenceCoordinator>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<PersistenceCoordinator>());
        builder.Services.AddOperatorAuthentication(isOpenApiGeneration);
        builder.Services.AddHostedService<PersistenceMaintenanceHostedService>();
        builder.Services.AddSingleton<InputArtifactCoordinator>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<InputArtifactCoordinator>());
        builder.Services.AddSingleton<EngineSupervisor>();
        builder.Services.AddSingleton(sp => sp.GetRequiredService<EngineSupervisor>().StateStore);
        builder.Services.AddSingleton(sp => sp.GetRequiredService<EngineSupervisor>().Runtime);
        builder.Services.AddSingleton(sp => sp.GetRequiredService<EngineSupervisor>().Submissions);
        builder.Services.AddSingleton<JobReadService>();
        builder.Services.AddSingleton<TransferReadService>();
        builder.Services.AddSingleton<TransferAnalyticsFacade>();
        builder.Services.AddSingleton<PeerBrowseCursorCodec>();
        builder.Services.AddSingleton<JobPreviewCursorCodec>();
        builder.Services.AddSingleton<SubmissionCommitCoordinator>();
        builder.Services.AddSingleton<JobPreviewCoordinator>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<JobPreviewCoordinator>());
        builder.Services.AddSingleton<SearchViewCursorCodec>();
        builder.Services.AddSingleton<SearchViewCoordinator>();
        builder.Services.AddSingleton<ServerEventBroadcaster>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<ServerEventBroadcaster>());
        builder.Services.AddHostedService<EngineRuntimeHostedService>();
        builder.Services.AddSingleton<Wishlists.WishlistService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Wishlists.WishlistService>());
        builder.Services.AddSingleton<WrongDownloads>();
        builder.Services.AddSingleton<UpdateCheck>();
        string searchCompletions = Path.Combine(SockseekDataPaths.ResolveDataDirectory(options.Persistence.DataDirectory), "search-completions");
        var artistIndex = new SearchCompletions.ArtistIndex(searchCompletions);
        builder.Services.AddSingleton<Sockseek.Core.Extractors.IArtistCatalogue>(artistIndex);
        builder.Services.AddSingleton(sp => new SearchCompletions.SearchCompletionService(
            sp.GetRequiredService<ILogger<SearchCompletions.SearchCompletionService>>(), searchCompletions,
            () => sp.GetRequiredService<SearchCompletions.SearchCompletionIndex>().Wake(), artistIndex));
        builder.Services.AddSingleton(sp =>
        {
            var index = new SearchCompletions.SearchCompletionIndex(sp.GetRequiredService<IOptions<ServerOptions>>(),
                sp.GetRequiredService<EngineStateStore>(), sp.GetRequiredService<ILogger<SearchCompletions.SearchCompletionIndex>>(),
                searchCompletions);
            // A changed setting may choose, change or turn off the index, or covers.
            sp.GetRequiredService<DaemonRuntime>().HostOptionsReloaded += index.OptionsChanged;
            return index;
        });
        builder.Services.AddHostedService(sp => sp.GetRequiredService<SearchCompletions.SearchCompletionIndex>());
        builder.Services.AddSingleton<SearchCompletions.SearchCompletionCovers>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<UpdateCheck>());
        builder.Services.AddHostedService(sp => sp.GetRequiredService<SearchViewCoordinator>());

        configureServices?.Invoke(builder.Services);
        var app = builder.Build();
        app.Lifetime.ApplicationStopping.Register(() => ServerLogMessages.DaemonStopping(app.Logger));

        // Resolve the live contract before accepting requests. Lazy configuration
        // of these broad graphs otherwise blocks unrelated first responses on
        // System.Text.Json's shared metadata lock. This is startup work, not a
        // serialization shortcut: retain full metadata and normal async streaming.
        var wireJson = app.Services.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
        wireJson.MakeReadOnly();
        foreach (Type response in new[] { typeof(StateSnapshotDto), typeof(StateUpdateBatchDto), typeof(TransferTimelineUpdateDto) })
            wireJson.GetTypeInfo(response);

        app.UseForwardedHeaders();
        app.UseResponseCompression();

        app.Use(async (context, next) =>
        {
            try
            {
                await next(context);
                // Every API error carries the same body, including a plain "not found"
                // and a request the framework could not bind.
                ApiErrorDto? bare = context.Response.StatusCode switch
                {
                    StatusCodes.Status404NotFound => new("Not found.", "not-found"),
                    StatusCodes.Status400BadRequest => new("The request is not valid.", "invalid-request"),
                    _ => null,
                };
                if (bare != null && !context.Response.HasStarted && context.Request.Path.StartsWithSegments("/api"))
                    await context.Response.WriteAsJsonAsync(bare, context.RequestAborted);
            }
            catch (PersistenceHandoffException exception)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                await context.Response.WriteAsJsonAsync(
                    new ApiErrorDto(exception.Message, "history-unavailable"),
                    context.RequestAborted);
            }
            // The API's shared error contract, so endpoints only handle what is
            // particular to them: a feature that is switched off, and bad input.
            catch (NotSupportedException exception) when (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                await context.Response.WriteAsJsonAsync(
                    new ApiErrorDto(exception.Message, "feature-unavailable"), context.RequestAborted);
            }
            catch (BadHttpRequestException exception) when (!context.Response.HasStarted)
            {
                string message = exception.InnerException is JsonException { Path: { Length: > 0 } path }
                    ? $"The request body is not valid at '{path}'."
                    : exception.Message;
                app.Logger.LogDebug(exception, "Rejected a request with status {StatusCode}", exception.StatusCode);
                context.Response.StatusCode = exception.StatusCode;
                await context.Response.WriteAsJsonAsync(
                    new ApiErrorDto(message, "invalid-request"), context.RequestAborted);
            }
            catch (Exception exception) when (ApiErrors.IsInvalidRequest(exception) && !context.Response.HasStarted)
            {
                await ApiErrors.BadRequest(exception).ExecuteAsync(context);
            }
        });

        bool hasWebUi = WebUiHosting.Map(app);

        // The public SPA shell/assets must load before the authenticated API boundary.
        app.UseOperatorAuthentication();
        app.Use(async (context, next) =>
        {
            if (!context.Request.Path.StartsWithSegments("/" + LiveProtocol.HubPath))
            {
                await next(context);
                return;
            }
            // Reconnects can arrive after SignalR closes existing connections but
            // before Kestrel stops listening. Reject before the hub handshake so
            // clients retry; a hub-level Abort would send a non-reconnectable close.
            if (app.Lifetime.ApplicationStopping.IsCancellationRequested)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            using var stopping = app.Lifetime.ApplicationStopping.Register(context.Abort);
            await next(context);
        });
        app.MapOpenApi("/api/openapi.json");
        AuthenticationEndpoints.Map(app);
        MapEndpoints(app);
        if (!hasWebUi)
            app.MapGet("/", () => Results.Redirect("api/server/info"))
                .AllowAnonymous()
                .ExcludeFromDescription();
        app.Map("/api/{**unmatched}", () => Results.NotFound());
        return app;
    }

    private static void MapEndpoints(WebApplication app)
    {
        UserProfileEndpoints.Map(app);
        SearchCompletions.SearchCompletionEndpoints.Map(app);
        UserBrowseEndpoints.Map(app);
        InputArtifactEndpoints.Map(app);
        JobPreviewEndpoints.Map(app);
        SearchViewEndpoints.Map(app);
        ServerEndpoints.Map(app);
        ChatEndpoints.Map(app);
        JobEndpoints.Map(app);
        Wishlists.WishlistEndpoints.Map(app);
        TransferEndpoints.Map(app);
        SharingEndpoints.Map(app);
    }
}
