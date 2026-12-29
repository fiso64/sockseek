using System.Net;
using System.Text.Encodings.Web;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.OpenApi;
using Sockseek.Api;

namespace Sockseek.Server.Authentication;

internal static class AuthSetup
{
    internal const string ApiKeyScheme = "ApiKey";
    internal const string CookieScheme = "Browser";
    internal const string ApiKeyHeader = "X-API-Key";
    internal const string AntiforgeryHeader = "X-CSRF-Token";

    public static void AddAuthenticationContract(this OpenApiOptions options)
    {
        options.AddDocumentTransformer((document, _, _) =>
        {
            document.Components ??= new();
            document.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
            {
                [ApiKeyScheme] = new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.ApiKey, In = ParameterLocation.Header, Name = ApiKeyHeader,
                    Description = "An API key, which needs the scope that the endpoint names, if any. Full opens every endpoint, and Downloads also those of Manual. "
                        + "Explicit invalid keys never fall back to cookies.",
                },
                [CookieScheme] = new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.ApiKey, In = ParameterLocation.Cookie, Name = "sockseek-session",
                    Description = "Web interface session; mutations additionally require X-CSRF-Token from /api/auth/session.",
                },
            };
            return Task.CompletedTask;
        });
        options.AddOperationTransformer((operation, context, _) =>
        {
            bool anonymous = context.Description.ActionDescriptor.EndpointMetadata.OfType<IAllowAnonymous>().Any();
            var scopes = ApiKeyScopes.Needed(context.Description.ActionDescriptor.EndpointMetadata).Scopes;
            // One of these is enough. An empty one is for any key.
            List<string>[] keys = scopes.Count == Enum.GetValues<ApiKeyScope>().Length ? [[]] : [.. scopes.Select(scope => new List<string> { scope.ToString() })];
            operation.Security = anonymous ? [] :
            [
                .. keys.Select(key => new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(ApiKeyScheme, context.Document)] = key }),
                new() { [new OpenApiSecuritySchemeReference(CookieScheme, context.Document)] = [] },
            ];
            if (!anonymous)
            {
                operation.Responses ??= new();
                operation.Responses.TryAdd("401", new OpenApiResponse { Description = "Authentication required or credential expired/revoked." });
                operation.Responses.TryAdd("403", new OpenApiResponse());
                operation.Responses["403"].Description = ApiKeyScopes.DescribeRefusal(context.Description.ActionDescriptor.EndpointMetadata);
            }
            return Task.CompletedTask;
        });
    }

    /// <summary>The API key a request carries: in its header, or in the query on endpoints marked with <see cref="ApiKeyInQuery"/>.</summary>
    internal static StringValues ReadApiKey(HttpRequest request)
        => request.Headers.TryGetValue(ApiKeyHeader, out var header) ? header
            : request.HttpContext.GetEndpoint()?.Metadata.GetMetadata<ApiKeyInQuery>() is { } query ? request.Query[query.Parameter]
            : StringValues.Empty;

    public static void AddOperatorAuthentication(this IServiceCollection services, bool schemaOnly)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<OperatorAuthentication>();
        if (!schemaOnly) services.AddHostedService(sp => sp.GetRequiredService<OperatorAuthentication>());
        services.AddAuthentication("Operator")
            .AddPolicyScheme("Operator", null, scheme => scheme.ForwardDefaultSelector = context =>
                !context.RequestServices.GetRequiredService<IOptions<ServerOptions>>().Value.Authentication.Enabled
                || ReadApiKey(context.Request).Count > 0 ? ApiKeyScheme : CookieScheme)
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyScheme, _ => { })
            .AddCookie(CookieScheme);
        services.AddOptions<CookieAuthenticationOptions>(CookieScheme)
            .Configure<OperatorAuthentication, TimeProvider>((cookie, owner, clock) =>
            {
                cookie.Cookie.Name = "sockseek-session";
                cookie.Cookie.HttpOnly = true;
                cookie.Cookie.SameSite = SameSiteMode.Strict;
                cookie.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                cookie.SlidingExpiration = false;
                cookie.SessionStore = owner;
                cookie.TimeProvider = clock;
                cookie.Events.OnRedirectToLogin = context => Reject(context.HttpContext, 401, ApiErrorCodes.AuthenticationRequired);
                cookie.Events.OnRedirectToAccessDenied = context => Reject(context.HttpContext, 403, ApiErrorCodes.Forbidden);
            });
        var policy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().RequireAssertion(ApiKeyScopes.Admits).Build();
        services.AddAuthorizationBuilder().SetDefaultPolicy(policy).SetFallbackPolicy(policy);
        services.AddAntiforgery(options => options.HeaderName = AntiforgeryHeader);
        services.Configure<AntiforgeryOptions>(antiforgery =>
        {
            antiforgery.Cookie.Name = "sockseek-csrf";
            antiforgery.Cookie.SameSite = SameSiteMode.Strict;
            antiforgery.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        });
        services.Configure<ForwardedHeadersOptions>(forwarded =>
        {
            forwarded.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
                | ForwardedHeaders.XForwardedPrefix;
            forwarded.ForwardLimit = 1;
        });
        services.AddOptions<ForwardedHeadersOptions>().Configure<IOptions<ServerOptions>>((forwarded, server) =>
        {
            forwarded.KnownIPNetworks.Clear();
            forwarded.KnownProxies.Clear();
            // Empty framework allowlists mean "trust everyone", not "trust nobody".
            if (server.Value.Authentication.TrustedProxies.Length == 0)
                forwarded.ForwardedHeaders = ForwardedHeaders.None;
            foreach (string address in server.Value.Authentication.TrustedProxies)
                forwarded.KnownProxies.Add(IPAddress.Parse(address));
        });
        // One bounded, application-wide limiter protects the single account without per-IP state growth.
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = (context, _) => new ValueTask(Reject(context.HttpContext, 429, ApiErrorCodes.LoginRateLimited));
            options.AddPolicy("Login", _ => RateLimitPartition.GetTokenBucketLimiter("operator", _ => new()
            {
                TokenLimit = 10, TokensPerPeriod = 5, ReplenishmentPeriod = TimeSpan.FromMinutes(1),
                AutoReplenishment = true, QueueLimit = 0,
            }));
        });
        services.AddSingleton<AuthenticationHubFilter>();
        services.Configure<HubOptions>(hub => hub.AddFilter<AuthenticationHubFilter>());
    }

    // Names nobody can register on the internet. One without a dot is local too.
    private static readonly string[] LocalDomains = [".localhost", ".local", ".localdomain", ".lan", ".home", ".home.arpa", ".internal"];

    /// <summary>
    /// Whether a daemon without sign-in answers to this name. Any website can point its own domain at this
    /// daemon, which then looks like that website to the browsers visiting it (DNS rebinding). With sign-in,
    /// the session cookie stays out of reach there.
    /// </summary>
    internal static bool IsOwnHost(string host, string[] allowedHosts)
        => !host.Contains('.') || IPAddress.TryParse(host, out _)
            || LocalDomains.Any(domain => host.EndsWith(domain, StringComparison.OrdinalIgnoreCase))
            || allowedHosts.Contains(host, StringComparer.OrdinalIgnoreCase);

    public static void UseOperatorAuthentication(this WebApplication app)
    {
        app.Use((context, next) =>
        {
            var options = context.RequestServices.GetRequiredService<IOptions<ServerOptions>>().Value.Authentication;
            return options.Enabled || IsOwnHost(context.Request.Host.Host, options.AllowedHosts)
                ? next(context) : Reject(context, 403, ApiErrorCodes.HostRejected);
        });
        app.UseAuthentication();
        app.Use(async (context, next) =>
        {
            if (!context.Request.Path.StartsWithSegments("/api")) { await next(context); return; }
            // This also protects WebSocket upgrades; CORS does not apply to WebSockets.
            var origin = context.Request.Headers.Origin;
            if (origin.Count > 0 && (origin.Count != 1 || !Uri.TryCreate(origin[0], UriKind.Absolute, out var uri)
                || uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0
                || !Uri.TryCreate($"{context.Request.Scheme}://{context.Request.Host}", UriKind.Absolute, out var server)
                || uri.Scheme != server.Scheme || uri.IdnHost != server.IdnHost || uri.Port != server.Port))
            {
                await Reject(context, 403, ApiErrorCodes.OriginRejected);
                return;
            }
            if (context.Request.Headers["Sec-Fetch-Site"] == "cross-site")
            {
                await Reject(context, 403, ApiErrorCodes.OriginRejected);
                return;
            }
            bool safeMethod = HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)
                || HttpMethods.IsOptions(context.Request.Method);
            bool apiKey = context.User.Identity?.AuthenticationType == ApiKeyScheme;
            // SignalR browser transports use origin checks; native clients authenticate with a header.
            bool hub = context.Request.Path.StartsWithSegments("/api/events");
            if (!safeMethod && !apiKey && !hub && (IsBrowser(context) || context.Request.Path == "/api/auth/login"))
            {
                try { await context.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context); }
                catch (AntiforgeryValidationException)
                {
                    await Reject(context, 400, ApiErrorCodes.AntiforgeryRejected);
                    return;
                }
            }
            await next(context);
        });
        app.UseAuthorization();
        app.UseRateLimiter();
    }

    private static bool IsBrowser(HttpContext context)
        => context.User.Identity?.AuthenticationType == CookieScheme || context.Request.Headers.Origin.Count > 0
            || context.Request.Headers.ContainsKey("Sec-Fetch-Site");

    /// <summary>What sent a request, as a log names it.</summary>
    internal static string DescribeClient(HttpContext context)
        => context.User.Identity is { AuthenticationType: ApiKeyScheme } key ? $"API key {key.Name}"
            : IsBrowser(context) ? "the web interface" : "an API client";

    internal static Task Reject(HttpContext context, int status, string code)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new ApiErrorDto(code switch
        {
            ApiErrorCodes.OriginRejected => "The request's origin does not match this server. Behind a reverse proxy, add its address to trusted-proxies.",
            ApiErrorCodes.HostRejected => "Without sign-in, Sockseek only answers to IP addresses and local names. To use this address, add its name to allowed-hosts.",
            ApiErrorCodes.AuthenticationRequired => "Authentication is required.",
            ApiErrorCodes.AntiforgeryRejected => "The browser security token is missing or invalid. Refresh and retry.",
            ApiErrorCodes.LoginRateLimited => "Too many login attempts. Try again shortly.",
            _ => "Access denied.",
        }, code));
    }
}

/// <summary>Marks endpoints of foreign protocols, whose clients can only send the API key as this query parameter.</summary>
internal sealed record ApiKeyInQuery(string Parameter);

internal sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> schemes, ILoggerFactory logger, UrlEncoder encoder,
    IOptions<ServerOptions> server, OperatorAuthentication owner)
    : AuthenticationHandler<AuthenticationSchemeOptions>(schemes, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!server.Value.Authentication.Enabled)
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
                OperatorAuthentication.Principal("Operator", "NoAuth"), Scheme.Name)));
        var keys = AuthSetup.ReadApiKey(Request);
        var user = keys.Count == 1 ? owner.AuthenticateKey(keys[0]!) : null;
        return Task.FromResult(user is null ? AuthenticateResult.Fail("Invalid API key.")
            : AuthenticateResult.Success(new AuthenticationTicket(user, Scheme.Name)));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
        => AuthSetup.Reject(Context, 401, ApiErrorCodes.AuthenticationRequired);
    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
        => ApiKeyScopes.Refuse(ApiKeyScopes.DescribeRefusal(Context.GetEndpoint()?.Metadata)).ExecuteAsync(Context);
}

internal sealed class AuthenticationHubFilter(OperatorAuthentication owner) : IHubFilter
{
    private static readonly object RegistrationKey = new();

    public ValueTask<object?> InvokeMethodAsync(HubInvocationContext invocation, Func<HubInvocationContext, ValueTask<object?>> next)
    {
        object[] metadata = invocation.HubMethod.GetCustomAttributes(inherit: false);
        return ApiKeyScopes.Admits(invocation.Context.User!, metadata) ? next(invocation)
            : throw new HubException(ApiKeyScopes.DescribeRefusal(metadata));
    }

    public async Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
    {
        var registration = owner.ObserveRevocation(context.Context.User!, context.Context.Abort);
        context.Context.Items[RegistrationKey] = registration;
        try { await next(context); }
        catch { registration.Dispose(); throw; }
    }

    public async Task OnDisconnectedAsync(HubLifetimeContext context, Exception? exception,
        Func<HubLifetimeContext, Exception?, Task> next)
    {
        if (context.Context.Items.Remove(RegistrationKey, out var item)
            && item is CancellationTokenRegistration registration) registration.Dispose();
        await next(context, exception);
    }
}
