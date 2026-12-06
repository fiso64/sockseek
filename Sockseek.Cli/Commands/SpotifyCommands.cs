using Sockseek.Core.Extractors;
using SpotifyAPI.Web.Auth;

namespace Sockseek.Cli;

/// <summary>
/// Logs in to Spotify. That needs a browser on this machine, which a daemon on
/// a server doesn't have, so it happens here once and Sockseek keeps the token.
/// </summary>
internal static class SpotifyCommands
{
    public static async Task<Program.CliExitCode> LogInAsync(
        ConfiguredCommandInvocation invocation, CancellationToken cancellationToken)
    {
        var spotify = invocation.Download.Spotify;
        if (string.IsNullOrEmpty(spotify.ClientId) || string.IsNullOrEmpty(spotify.ClientSecret))
            return ConfiguredCommandDispatcher.Usage("Set spotify-id and spotify-secret first.");
        try
        {
            string refresh = await Spotify.LogInAsync(spotify, url =>
            {
                Console.WriteLine($"Log in to Spotify in your browser. If it doesn't open, visit:\n{url}\n");
                try { BrowserUtil.Open(url); } catch { }
            }, cancellationToken).ConfigureAwait(false);
            Console.WriteLine($"Logged in. Set spotify-refresh to:\n{refresh}");
            return Program.CliExitCode.Success;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine(ex.Message);
            return Program.CliExitCode.WorkFailed;
        }
    }
}
