using Sockseek.Api;
using Sockseek.Core.Settings;

using static Sockseek.Cli.CommandArguments;

namespace Sockseek.Cli;

/// <summary>
/// `sockseek settings`: the web UI's settings page for a terminal. A remote run
/// asks the daemon; a local run edits the same stored settings file while no
/// daemon uses that data directory.
/// </summary>
internal static class SettingsCommands
{
    public static async Task<Program.CliExitCode> RunAsync(ConfiguredCommandInvocation invocation, CancellationToken ct)
    {
        string[] args = invocation.CommandArguments.Skip(1).ToArray();
        Func<CancellationToken, Task<DaemonSettingsDto>> read;
        Func<DaemonSettingsUpdateDto, CancellationToken, Task<DaemonSettingsDto>> update;
        HttpClient? http = null;
        if (invocation.Remote.IsEnabled)
        {
            http = invocation.Remote.CreateHttpClient();
            var api = new SockseekApiClient(http);
            (read, update) = (api.GetSettingsAsync, api.UpdateSettingsAsync);
        }
        else
        {
            // No daemon flags apply here: only the file and the stored settings.
            var none = ConfigManager.ParseInvocation([]);
            string path = StoredSettings.PathFor(invocation.Daemon.DataDirectory);
            DaemonConfiguration Current() => StoredSettings.Resolve(invocation.ConfigFile, none, StoredSettings.Read(path));
            read = _ => Task.FromResult(StoredSettings.Describe(Current(), none, 0));
            update = (changes, _) =>
            {
                // A running daemon knows its own command line and policy, and writes this file
                // itself. As root, the new file would belong to root and the daemon's user could not read it.
                if (Environment.IsPrivilegedProcess)
                    throw new ArgumentException("Run 'sockseek settings' as the user the daemon runs as, or use --remote.");
                using var owner = AcquireDataDirectory(invocation.Daemon.DataDirectory);
                string text = StoredSettings.Check(() =>
                {
                    string edited = StoredSettings.Edit(Current(), none, changes.Changes);
                    StoredSettings.Resolve(invocation.ConfigFile, none, edited);
                    return edited;
                });
                StoredSettings.Write(path, text);
                return Task.FromResult(StoredSettings.Describe(Current(), none, 0));
            };
        }

        using (http)
        {
            try
            {
                switch (args.Where(arg => arg is not ("--all" or "--json")).ToArray())
                {
                    case [] or ["list"]:
                        bool all = Flag(args, "--all");
                        Print((await read(ct)).Settings.Where(setting => all || setting.Source != SettingSource.Default), Json(args));
                        break;
                    case ["get", var name]:
                        Print([Find(await read(ct), name)], Json(args));
                        break;
                    case ["set", var name, .. var values] when values.Length != 0:
                        // One value is read as the configuration file reads it ("a, b" is two items); several are the items.
                        bool list = Find(await read(ct), name).Type == SettingType.List && values.Length > 1;
                        var stored = await update(new([list ? new(name, Items: values) : new(name, string.Join(' ', values))]), ct);
                        Print([Find(stored, name)], Json(args));
                        break;
                    case ["unset", var name]:
                        Print([Find(await update(new([new(name, Unset: true)]), ct), name)], Json(args));
                        break;
                    default:
                        Help.PrintHelp("settings");
                        break;
                }
            }
            // A rejected change reads the same whether the daemon or this process refused it.
            catch (Exception ex) when (ex is SockseekApiRequestException or ArgumentException)
            {
                Console.Error.WriteLine(ex.Message);
                return Program.CliExitCode.WorkFailed;
            }
        }
        return Program.CliExitCode.Success;
    }

    private static IDisposable AcquireDataDirectory(string? dataDirectory)
    {
        try
        {
            return Sockseek.Persistence.Sqlite.SqliteDatabaseOwner.Acquire(
                new(Sockseek.Server.SockseekDataPaths.ResolveDatabasePath(dataDirectory)));
        }
        catch (InvalidOperationException)
        {
            throw new ArgumentException("The daemon is running: change its settings in the interface or with --remote.");
        }
    }

    private static SettingDto Find(DaemonSettingsDto settings, string name)
    {
        name = name.TrimStart('-');
        // The daemon also accepts an option's other names and no- spellings; show the one it lists.
        var option = ConfigManager.FindOption(name);
        string listed = (option?.Positive ?? option)?.Name ?? name;
        return settings.Settings.FirstOrDefault(setting => setting.Name == name || setting.Name == listed)
            ?? throw new ArgumentException(StoredSettings.NotStorable(name) ?? $"Unknown setting '{name}'.");
    }

    private static void Print(IEnumerable<SettingDto> settings, bool json)
    {
        if (json)
        {
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize<IReadOnlyList<SettingDto>>(settings.ToList(), SockseekApiJson.CreateSerializerOptions()));
            return;
        }
        foreach (var setting in settings)
        {
            string value = setting.Secret ? (setting.Source == SettingSource.Default ? "" : "(set)")
                : setting.Value?.Items is { } items ? string.Join(", ", items) : setting.Value?.Text ?? "";
            string note = setting.Locked is { } locked && setting.Stored != null ? $", stored value not in effect ({SettingParser.EnumName(locked)})" : "";
            Console.WriteLine($"{setting.Name} = {value}\t[{SettingParser.EnumName(setting.Source)}{note}{(setting.RestartRequired ? ", needs restart" : "")}]");
        }
    }
}
