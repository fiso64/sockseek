using Sockseek.Api;
using Sockseek.Core.Services;
using Sockseek.Server.Persistence;
using Sockseek.Persistence.Sqlite;

namespace Sockseek.Server;

internal static class ServerEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/server/info", (EngineSupervisor supervisor) => Results.Ok(supervisor.GetInfo()))
            .WithTags("Server")
            .WithSummary("Gets server identity and protocol information.")
            .Produces<ServerInfoDto>();

        app.MapGet("/api/server/status", (EngineSupervisor supervisor, SearchCompletions.SearchCompletionIndex index)
                => Results.Ok(supervisor.GetStatus() with { SearchIndex = index.GetStatus() }))
            .WithTags("Server")
            .WithSummary("Gets current daemon and Soulseek client status.")
            .Produces<ServerStatusDto>();

        // The settings endpoints answer only where the host owns a configuration and its operator allows remote settings.
        static IResult? Unavailable(IServiceProvider services, out IDaemonSettingsEditor editor)
        {
            editor = services.GetService<IDaemonSettingsEditor>()!;
            return editor == null ? Results.Json(new ApiErrorDto("This daemon has no editable settings.", "settings-unavailable"), statusCode: 404)
                : !editor.Enabled ? Results.Json(new ApiErrorDto("Remote settings are disabled by this daemon's settings policy.", "settings-disabled"), statusCode: 403)
                : null;
        }

        app.MapGet("/api/settings", (IServiceProvider services) =>
                Unavailable(services, out var editor) ?? Results.Ok(editor.Read()))
            .WithTags("Server")
            .WithSummary("Gets every daemon setting with its effective value and where it comes from.")
            .Produces<DaemonSettingsDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound);

        app.MapPatch("/api/settings", async (
            DaemonSettingsUpdateDto update, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            if (Unavailable(services, out var editor) is { } unavailable) return unavailable;
            try { return Results.Ok(await editor.UpdateAsync(update, cancellationToken)); }
            catch (ArgumentException ex) { return Results.BadRequest(new ApiErrorDto(ex.Message, "invalid-settings")); }
            catch (InvalidOperationException ex) { return Results.Json(new ApiErrorDto(ex.Message, "settings-not-applied"), statusCode: 503); }
        })
            .WithTags("Server")
            .WithSummary("Stores or removes daemon settings and applies them.")
            .WithDescription("All changes are validated together against the configuration file and command line before any is stored. Settings that need a restart are stored and reported through the configuration status.")
            .Produces<DaemonSettingsDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapPost("/api/server/restart", async (IServiceProvider services, CancellationToken cancellationToken) =>
        {
            if (Unavailable(services, out var editor) is { } unavailable) return unavailable;
            try
            {
                await editor.RestartAsync(cancellationToken);
                return Results.Accepted();
            }
            catch (ArgumentException ex) { return Results.BadRequest(new ApiErrorDto(ex.Message, "invalid-settings")); }
            catch (InvalidOperationException ex) { return Results.Json(new ApiErrorDto(ex.Message, "restart-unavailable"), statusCode: 409); }
        })
            .WithTags("Server")
            .WithSummary("Restarts the daemon in place so that settings which need a restart take effect.")
            .WithDescription("The process keeps running; connections drop and active transfers stop as they do on any restart. Refused while the configuration is invalid.")
            .Produces(StatusCodes.Status202Accepted)
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status409Conflict);

        static async Task<IResult> ChangeSessionAsync(EngineSupervisor supervisor, Func<SoulseekClientManager, Task> change)
        {
            if (supervisor.Runtime.SoulseekSession is not { } session)
                return Results.Json(new ApiErrorDto("The Soulseek session is unavailable.", "soulseek-unavailable"), statusCode: 503);
            try { await change(session); }
            catch (SoulseekConnectionUnavailableException ex)
            {
                return Results.Json(new ApiErrorDto(ex.Message, "soulseek-login-failed"), statusCode: 409);
            }
            return Results.Ok(supervisor.GetStatus().SoulseekClient);
        }

        app.MapPost("/api/soulseek/logout", (EngineSupervisor supervisor) =>
                ChangeSessionAsync(supervisor, session => session.LogOutAsync()))
            .WithTags("Server")
            .WithSummary("Logs the daemon out of Soulseek.")
            .WithDescription("The daemon stays logged out until a login or a restart. New searches and downloads wait for the next login; transfers already in progress continue.")
            .Produces<SoulseekClientStatusDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status409Conflict)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapPost("/api/soulseek/login", (EngineSupervisor supervisor) =>
                ChangeSessionAsync(supervisor, session => session.LogInAsync()))
            .WithTags("Server")
            .WithSummary("Logs the daemon back in to Soulseek after a logout.")
            .WithDescription("Returns before the login completes. Follow the daemon state for its outcome.")
            .Produces<SoulseekClientStatusDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status409Conflict)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapGet("/api/daemon/snapshot", (EngineStateStore stateStore, DaemonStateDetail? detail) =>
                Results.Ok(stateStore.GetDaemonSnapshot(detail ?? DaemonStateDetail.Full)))
            .WithTags("Live State")
            .WithSummary("Gets the bounded daemon replication snapshot and stream position.")
            .WithDescription("Contains active workflows and the jobs and transfers needed to render them. Retained terminal history remains paginated.")
            .Produces<StateSnapshotDto>();

        app.MapPost("/api/persistence/integrity", async (
            PersistenceCoordinator coordinator, CancellationToken cancellationToken) =>
        {
            return Results.Ok(await coordinator.CheckIntegrityAsync(cancellationToken));
        })
            .WithTags("Persistence")
            .WithSummary("Runs SQLite integrity_check against the live database.")
            .Produces<PersistenceIntegrityResultDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest);

        app.MapPost("/api/persistence/backup", async (
            PersistenceBackupRequestDto request,
            PersistenceCoordinator coordinator,
            CancellationToken cancellationToken) =>
        {
            try { return Results.Ok(await coordinator.BackupAsync(request.BackupPath, cancellationToken)); }
            catch (PersistenceDatabaseUnavailableException ex)
            {
                return Results.Json(new ApiErrorDto(ex.Message, "history-unavailable"), statusCode: 503);
            }
        })
            .WithTags("Persistence")
            .WithSummary("Creates and independently verifies a WAL-safe online backup.")
            .Produces<PersistenceBackupResultDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapPost("/api/persistence/checkpoint", async (
            PersistenceCoordinator coordinator, CancellationToken cancellationToken) =>
        {
            return Results.Ok(await coordinator.CheckpointAsync(cancellationToken));
        })
            .WithTags("Persistence")
            .WithSummary("Requests a bounded passive WAL checkpoint.")
            .Produces<PersistenceCheckpointResultDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest);

        app.MapPost("/api/persistence/retention", async (
            PersistenceCoordinator coordinator, CancellationToken cancellationToken) =>
        {
            return Results.Ok(await coordinator.RunRetentionAsync(cancellationToken));
        })
            .WithTags("Persistence")
            .WithSummary("Runs one bounded retention batch.")
            .Produces<PersistenceRetentionResultDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest);

        app.MapHub<ServerEventHub>("/api/events", options =>
        {
            options.CloseOnAuthenticationExpiration = true;
            // Sessions have fixed expiry; API keys are revoked rather than refreshed.
            options.EnableAuthenticationRefresh = false;
        })
            .RequireAuthorization();
    }
}
