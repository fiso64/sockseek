using System.Reflection;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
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
            // A misspelled or missing field is an error, not a silently different request.
            jsonOptions.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
            jsonOptions.SerializerOptions.RespectNullableAnnotations = true;
            SockseekApiJson.ConfigureSerializerOptions(jsonOptions.SerializerOptions);
            jsonOptions.SerializerOptions.TypeInfoResolver = jsonOptions.SerializerOptions.TypeInfoResolver!
                .WithAddedModifier(RequireFieldsWithoutDefault);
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
        // A lambda, because only then does the generator add the doc comments.
        builder.Services.AddOpenApi(options => ApiDocument.Configure(options));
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
        Lidarr.LidarrModule.AddLidarr(builder.Services);
        builder.Services.AddHostedService<EngineRuntimeHostedService>();
        builder.Services.AddSingleton<Wishlists.WishlistService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Wishlists.WishlistService>());
        builder.Services.AddSingleton<JobReruns>();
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
                if (context.Response.StatusCode >= 400 && !context.Response.HasStarted
                    && context.Request.Path.StartsWithSegments("/api"))
                    await context.Response.WriteAsJsonAsync(BareError(context.Response.StatusCode), context.RequestAborted);
            }
            catch (PersistenceHandoffException exception)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                await context.Response.WriteAsJsonAsync(
                    new ApiErrorDto(exception.Message, ApiErrorCodes.HistoryUnavailable),
                    context.RequestAborted);
            }
            // The API's shared error contract, so endpoints only handle what is
            // particular to them: a feature that is switched off, and bad input.
            // The JSON reader's answer to an object that does not name its kind.
            catch (NotSupportedException exception) when (!context.Response.HasStarted && exception.Source == typeof(JsonSerializer).Assembly.GetName().Name)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsJsonAsync(
                    new ApiErrorDto("The request body holds an object without its 'kind'.", ApiErrorCodes.InvalidRequest), context.RequestAborted);
            }
            catch (NotSupportedException exception) when (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                await context.Response.WriteAsJsonAsync(
                    new ApiErrorDto(exception.Message, ApiErrorCodes.FeatureUnavailable), context.RequestAborted);
            }
            catch (BadHttpRequestException exception) when (!context.Response.HasStarted)
            {
                string message = ApiErrors.UnreadableRequest(exception);
                app.Logger.LogDebug(exception, "Rejected a request with status {StatusCode}", exception.StatusCode);
                context.Response.StatusCode = exception.StatusCode;
                await context.Response.WriteAsJsonAsync(
                    new ApiErrorDto(message, exception.StatusCode == StatusCodes.Status400BadRequest
                        ? ApiErrorCodes.InvalidRequest : BareError(exception.StatusCode).Code), context.RequestAborted);
            }
            catch (Exception exception) when (ApiErrors.IsInvalidRequest(exception) && !context.Response.HasStarted)
            {
                await ApiErrors.BadRequest(exception).ExecuteAsync(context);
            }
            catch (Exception exception) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested
                && context.Request.Path.StartsWithSegments("/api"))
            {
                app.Logger.LogError(exception, "Request {Method} {Path} failed", context.Request.Method, context.Request.Path);
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await context.Response.WriteAsJsonAsync(BareError(StatusCodes.Status500InternalServerError), context.RequestAborted);
            }
        });

        RequestDelegate? webUiShell = WebUiHosting.Map(app);

        // The public SPA shell/assets must load before the authenticated API boundary.
        app.UseRouting();
        if (webUiShell is not null)
            app.UseShellFallback(webUiShell);
        app.UseOperatorAuthentication();
        // Which client asked for what. Logs do not name peers, so a path that does is logged as its route.
        app.Use(async (context, next) =>
        {
            await next(context);
            if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)) return;
            app.Logger.LogDebug("{Method} {Path} from {Client}: {StatusCode}", context.Request.Method,
                context.Request.RouteValues.ContainsKey("username") ? (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText : context.Request.Path,
                AuthSetup.DescribeClient(context), context.Response.StatusCode);
        });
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
        app.MapOpenApi("/api/openapi.json").ForAnyKey();
        MapEndpoints(app);
        if (webUiShell is null)
            app.MapGet("/", () => Results.Redirect("api/server/info"))
                .AllowAnonymous()
                .ExcludeFromDescription();
        return app;
    }

    // The published schema marks these fields as required; a request without one is
    // refused by name rather than run with a null or a zero.
    private static void RequireFieldsWithoutDefault(JsonTypeInfo type)
    {
        foreach (var property in type.Properties)
            if (property.AssociatedParameter is { HasDefaultValue: false, IsMemberInitializer: false } parameter
                && !parameter.IsNullable && Nullable.GetUnderlyingType(parameter.ParameterType) is null)
                property.IsRequired = true;
    }

    private static ApiErrorDto BareError(int status) => status switch
    {
        StatusCodes.Status400BadRequest => new("A value in the path or query is not valid. Names such as those of states and kinds are case-sensitive.", ApiErrorCodes.InvalidRequest),
        StatusCodes.Status401Unauthorized => new("Authentication is required.", ApiErrorCodes.AuthenticationRequired),
        StatusCodes.Status403Forbidden => new("Access denied.", ApiErrorCodes.Forbidden),
        StatusCodes.Status404NotFound => new("Not found.", ApiErrorCodes.NotFound),
        StatusCodes.Status405MethodNotAllowed => new("The endpoint does not accept this method.", ApiErrorCodes.MethodNotAllowed),
        StatusCodes.Status409Conflict => new("The request conflicts with the current state.", ApiErrorCodes.Conflict),
        StatusCodes.Status413PayloadTooLarge => new("The request body is too large.", ApiErrorCodes.RequestTooLarge),
        StatusCodes.Status415UnsupportedMediaType => new("The request body has an unsupported content type.", ApiErrorCodes.UnsupportedMediaType),
        StatusCodes.Status429TooManyRequests => new("Too many requests. Try again shortly.", ApiErrorCodes.RateLimited),
        StatusCodes.Status500InternalServerError => new("The daemon failed unexpectedly.", ApiErrorCodes.InternalError),
        StatusCodes.Status503ServiceUnavailable => new("The daemon cannot serve this right now.", ApiErrorCodes.Unavailable),
        _ => new($"The request failed with status {status}.", ApiErrorCodes.RequestFailed),
    };

    private static void MapEndpoints(WebApplication app)
    {
        app.MapHub<ServerEventHub>("/" + LiveProtocol.HubPath, options =>
        {
            options.CloseOnAuthenticationExpiration = true;
            // Sessions have fixed expiry; API keys are revoked rather than refreshed.
            options.EnableAuthenticationRefresh = false;
        })
            .ForKeys(ApiKeyScope.Downloads, ApiKeyScope.Chat);

        // Closed to API keys without full access, except where an endpoint or its group says otherwise.
        var api = app.MapGroup("").AddEndpointFilter(ApiKeyScopes.FilterAsync);
        IEndpointRouteBuilder For(ApiKeyScope scope) => api.MapGroup("").ForKeys(scope);
        UserProfileEndpoints.Map(For(ApiKeyScope.Downloads));
        SearchCompletions.SearchCompletionEndpoints.Map(For(ApiKeyScope.Downloads));
        UserBrowseEndpoints.Map(For(ApiKeyScope.Downloads));
        InputArtifactEndpoints.Map(For(ApiKeyScope.Downloads));
        JobPreviewEndpoints.Map(For(ApiKeyScope.Downloads));
        SearchViewEndpoints.Map(For(ApiKeyScope.Downloads));
        ServerEndpoints.Map(api);
        ChatEndpoints.Map(For(ApiKeyScope.Chat));
        JobEndpoints.Map(For(ApiKeyScope.Downloads));
        Lidarr.LidarrEndpoints.Map(For(ApiKeyScope.Lidarr));
        TransferEndpoints.Map(For(ApiKeyScope.Downloads));
        SharingEndpoints.Map(For(ApiKeyScope.Downloads));
        AuthenticationEndpoints.Map(api);
        Wishlists.WishlistEndpoints.Map(For(ApiKeyScope.Downloads));
    }
}
