using Sockseek.Api;

using static Sockseek.Cli.CommandArguments;

namespace Sockseek.Cli;

/// <summary>Shows and changes whether a daemon is logged in to Soulseek.</summary>
internal static class SoulseekCommands
{
    public static async Task<Program.CliExitCode> RunAsync(
        SockseekApiClient api, ConfiguredCommandInvocation invocation, CancellationToken cancellationToken)
    {
        var args = invocation.CommandArguments;
        string[] words = args.Where(argument => !argument.StartsWith('-')).ToArray();
        if (words.Length > 2 || args.Any(argument => argument.StartsWith('-') && OptionName(argument) != "--json"))
            return ConfiguredCommandDispatcher.Usage("Expected 'soulseek status|login|logout [--json]'.");

        string action = words.ElementAtOrDefault(1)?.ToLowerInvariant() ?? "status";
        SoulseekClientStatusDto status;
        switch (action)
        {
            case "status":
                status = (await api.GetDaemonSnapshotAsync(cancellationToken)).Daemon?.SoulseekClient
                    ?? throw new InvalidDataException("Daemon snapshot did not contain daemon state.");
                break;
            case "login": status = await api.LogInToSoulseekAsync(cancellationToken); break;
            case "logout": status = await api.LogOutOfSoulseekAsync(cancellationToken); break;
            default: return ConfiguredCommandDispatcher.Usage("Expected 'soulseek status|login|logout [--json]'.");
        }

        if (Json(args)) WriteJson(status);
        else Console.WriteLine(status switch
        {
            { LoggedOut: true } => "Logged out",
            { LoginFailed: true } => "Login failed",
            { IsReady: true, Username: { } user } => $"Logged in as {user}",
            { IsReady: true } => "Logged in",
            // The login that was asked for has yet to start.
            _ when action == "login" => "Logging in",
            { State: SoulseekConnectionState.Connecting or SoulseekConnectionState.Connected or SoulseekConnectionState.LoggingIn }
                => "Logging in",
            _ => "Disconnected",
        });
        return Program.CliExitCode.Success;
    }
}
