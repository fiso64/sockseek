using System.ComponentModel.DataAnnotations;
using Sockseek.Core.Settings;
using Sockseek.Server;

namespace Sockseek.Cli;

/// PreferUi: a stored setting replaces the configured one. PreferConfig: a stored
/// setting applies only where the configuration file sets nothing. Disabled:
/// stored settings are ignored and cannot be read or changed remotely.
public enum SettingsPolicy { PreferUi, PreferConfig, Disabled }

/// Settings consumed by the CLI launcher when hosting `Sockseek daemon`.
public class DaemonSettings
{
    // Embedding and CLI startup use the same defaults. Never expose these mutable
    // defaults or share their collections with a bound settings instance.
    private static readonly ServerOptions Defaults = new();

    [SettingOption("--web-ui-dir", DefaultProfileOnly = true, OperatorOnly = true)]
    public string? WebUiDirectory { get; set; }

    [SettingOption("--web-theme", DefaultProfileOnly = true), SettingReloadable]
    [Required, RegularExpression("^(flat|soft|2009)$")]
    public string WebTheme { get; set; } = Defaults.WebUi.Theme;

    [SettingOption("--web-color-scheme", DefaultProfileOnly = true), SettingReloadable]
    [Required, RegularExpression("^(dark|light|auto)$")]
    public string WebColorScheme { get; set; } = Defaults.WebUi.ColorScheme;

    [SettingOption("--web-default-search-mode", DefaultProfileOnly = true), SettingReloadable]
    [Required, RegularExpression("^(generic|track|album|song-groups|album-groups)$")]
    public string WebDefaultSearchMode { get; set; } = Defaults.WebUi.DefaultSearchMode;

    [SettingOption("--web-default-sort", DefaultProfileOnly = true), SettingReloadable]
    [Required, RegularExpression("^(relevance|upload-speed|queue-depth)$")]
    public string WebDefaultSort { get; set; } = Defaults.WebUi.DefaultSort;

    [SettingOption("--web-file-type-labels", DefaultProfileOnly = true), SettingReloadable]
    public bool WebFileTypeLabels { get; set; } = Defaults.WebUi.FileTypeLabels;

    [SettingOption("--web-sidebar-icons", DefaultProfileOnly = true), SettingReloadable]
    public bool WebSidebarIcons { get; set; } = Defaults.WebUi.SidebarIcons;

    [SettingOption("--web-search-completions", DefaultProfileOnly = true), SettingReloadable]
    public bool WebSearchCompletions { get; set; } = Defaults.WebUi.SearchCompletions;

    [SettingOption("--web-search-completion-index", DefaultProfileOnly = true), SettingReloadable]
    [RegularExpression("^(standard|full)$")]
    public string? WebSearchCompletionIndex { get; set; } = Defaults.WebUi.SearchCompletionIndex;

    [SettingOption("--web-search-completion-covers", DefaultProfileOnly = true), SettingReloadable]
    public bool WebSearchCompletionCovers { get; set; } = Defaults.WebUi.SearchCompletionCovers;

    [SettingOption("--index-relations", DefaultProfileOnly = true), SettingReloadable]
    public bool IndexRelations { get; set; }

    [SettingOption("--lidarr-url", Parser = nameof(ParseHttpUrl), DefaultProfileOnly = true), SettingReloadable]
    public string? LidarrUrl { get; set; }

    [SettingOption("--lidarr-api-key", DefaultProfileOnly = true, Secret = true), SettingReloadable]
    [SettingOption("--lidarr-api-key-file", DefaultProfileOnly = true, CredentialFile = true)]
    public string? LidarrApiKey { get; set; }

    [SettingOption("--lidarr-output-dir", DefaultProfileOnly = true), SettingReloadable]
    public string? LidarrOutputDir { get; set; }

    [SettingOption("--docs", DefaultProfileOnly = true), SettingReloadable]
    public bool ServeDocumentation { get; set; } = Defaults.ServeDocumentation;

    [SettingOption("--update-check", DefaultProfileOnly = true), SettingReloadable]
    public bool CheckForUpdates { get; set; } = true;

    [SettingOption("--config-watch", DefaultProfileOnly = true, OperatorOnly = true)]
    public bool ConfigWatch { get; set; } = true;

    /// For a parent process that owns the daemon's lifetime, such as the desktop app:
    /// the pipe closes when the parent exits, however it exits.
    [SettingOption("--stop-on-stdin-close", DefaultProfileOnly = true, OperatorOnly = true)]
    public bool StopOnStdinClose { get; set; }

    /// Whether stored settings (web UI, `sockseek settings`) win over the configuration file.
    [SettingOption("--web-settings-policy", DefaultProfileOnly = true, OperatorOnly = true), SettingReloadable]
    public SettingsPolicy SettingsPolicy { get; set; }

    [SettingOption("--web-username", DefaultProfileOnly = true, OperatorOnly = true)]
    public string WebUsername { get; set; } = Defaults.Authentication.Username;
    [SettingOption("--web-password-file", DefaultProfileOnly = true, OperatorOnly = true)]
    public string? WebPasswordFile { get; set; }
    [SettingOption("--web-password-hash", DefaultProfileOnly = true, OperatorOnly = true, Secret = true)]
    public string? WebPasswordHash { get; set; }
    [SettingOption("--web-session-lifetime", Parser = nameof(ParseSessionLifetime), DefaultProfileOnly = true), SettingReloadable]
    public TimeSpan WebSessionLifetime { get; set; } = Defaults.Authentication.SessionLifetime;
    [SettingOption("--trusted-proxies", ListSyntax = OptionListSyntax.CommaSeparated, DefaultProfileOnly = true, OperatorOnly = true)]
    public string[] TrustedProxies { get; set; } = [.. Defaults.Authentication.TrustedProxies];
    [SettingOption("--auth", DefaultProfileOnly = true, OperatorOnly = true)]
    public bool AuthenticationEnabled { get; set; } = Defaults.Authentication.Enabled;

    // Checked when the configuration is read, before the daemon tries to listen.
    private static string ParseListenIp(string value, string flag)
        => System.Net.IPAddress.TryParse(value, out _) ? value
            : throw new ArgumentException($"{flag} must be an IP address such as 127.0.0.1, 0.0.0.0, ::1 or ::.");

    private static string? ParseHttpUrl(string value, string flag)
        => value.Length == 0 ? null
            : Uri.TryCreate(value, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" ? value.TrimEnd('/')
            : throw new ArgumentException($"{flag} must be an address such as http://localhost:8686.");

    private static TimeSpan ParseSessionLifetime(string value, string flag)
    {
        if (TimeSpan.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var duration)
            && duration > TimeSpan.Zero && duration <= TimeSpan.FromDays(365)) return duration;
        throw new ArgumentException($"{flag} must be a positive TimeSpan no longer than 365 days.");
    }

    /// IP/interface used by `Sockseek daemon` for the HTTP/SignalR API.
    // Where the WebUI is reached: a change made through it could lock it out.
    [SettingOption("--daemon-ip", "--api-ip", "--server-ip", Parser = nameof(ParseListenIp), OperatorOnly = true)]
    public string ListenIp { get; set; } = "127.0.0.1";

    /// Port used by `Sockseek daemon` for the HTTP/SignalR API.
    [SettingOption("--daemon-port", "--api-port", "--server-port", OperatorOnly = true)]
    [Range(1, 65535, ErrorMessage = "{0} must be a TCP port between 1 and 65535.")]
    public int ListenPort { get; set; } = 5030;
    [SettingOption("--data-dir", OperatorOnly = true)]
    public string? DataDirectory { get; set; }
    [SettingOption("--retention")]
    public bool RetentionEnabled { get; set; } = Defaults.Persistence.RetentionEnabled;
    [SettingOption("--successful-job-retention-days", Parser = nameof(ParseRetentionDays))]
    public TimeSpan? CompletedJobRetention { get; set; } = Defaults.Persistence.CompletedJobHistoryAge;
    [SettingOption("--unsuccessful-job-retention-days", Parser = nameof(ParseRetentionDays))]
    public TimeSpan? UnsuccessfulJobRetention { get; set; } = Defaults.Persistence.UnsuccessfulJobHistoryAge;
    [SettingOption("--search-result-retention-days", Parser = nameof(ParseRetentionDays))]
    public TimeSpan? SearchResultRetention { get; set; } = Defaults.Persistence.SearchResultAge;
    [SettingOption("--transfer-retention-days", Parser = nameof(ParseRetentionDays))]
    public TimeSpan? TransferRetention { get; set; } = Defaults.Persistence.TransferHistoryAge;
    [SettingOption("--private-message-retention-days", Parser = nameof(ParseRetentionDays))]
    public TimeSpan? PrivateMessageRetention { get; set; } = Defaults.Persistence.PrivateMessageHistoryAge;
    [SettingOption("--room-message-retention-days", Parser = nameof(ParseRetentionDays))]
    public TimeSpan? RoomMessageRetention { get; set; } = Defaults.Persistence.RoomMessageHistoryAge;
    private static TimeSpan? ParseRetentionDays(string value, string flag)
    {
        if (value.Equals("forever", StringComparison.OrdinalIgnoreCase)) return null;
        double days = (double)SettingParser.Parse(value, typeof(double), flag)!;
        if (days <= 0 || !double.IsFinite(days))
            throw new ArgumentException($"{flag} must be a positive number of days or 'forever'.");
        return TimeSpan.FromDays(days);
    }

    /// <summary>The single translation from bound CLI/config settings to host options.</summary>
    public ServerOptions CreateServerOptions(EngineSettings engine, ConfigFile file, ParsedInvocation invocation)
    {
        var daemonEngine = SettingsCloner.Clone(engine);
        if (daemonEngine.LogLevel == LogLevel.Information)
            daemonEngine.LogLevel = LogLevel.Debug;
        var options = new ServerOptions
        {
            Authentication = CreateAuthenticationOptions(),
#if EMBEDDED_WEB_ASSETS
            WebAssetsAssembly = typeof(DaemonSettings).Assembly,
#endif
            WebUiDirectory = WebUiDirectory,
            Engine = daemonEngine,
            LaunchDownloadSettings = DownloadSettingsPatchDtoMapper.FromCore(invocation.DownloadSettings),
            LaunchProfileNames = invocation.ProfileName?
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [],
            Profiles = ConfigManager.CreateProfileCatalog(file),
            ConfigDir = file.ConfigDir,
            Persistence = new ServerPersistenceOptions
            {
                Enabled = true, DataDirectory = DataDirectory,
                RetentionEnabled = RetentionEnabled,
                CompletedJobHistoryAge = CompletedJobRetention,
                UnsuccessfulJobHistoryAge = UnsuccessfulJobRetention,
                SearchResultAge = SearchResultRetention,
                TransferHistoryAge = TransferRetention,
                PrivateMessageHistoryAge = PrivateMessageRetention,
                RoomMessageHistoryAge = RoomMessageRetention,
            },
        };
        ApplyReloadable(options);
        return options;
    }

    /// <summary>
    /// Every <see cref="SettingReloadableAttribute"/> setting of this class, written
    /// to the host's options: at startup, and again on each config reload. The
    /// host reads these where it uses them, so a reload costs nothing until then.
    /// </summary>
    public void ApplyReloadable(ServerOptions options)
    {
        options.WebUi = new(WebTheme, WebColorScheme, WebDefaultSearchMode, WebDefaultSort, WebFileTypeLabels, WebSidebarIcons, WebSearchCompletions,
            WebSearchCompletionCovers, WebSearchCompletionIndex);
        options.ServeDocumentation = ServeDocumentation;
        options.CheckForUpdates = CheckForUpdates;
        options.IndexRelations = IndexRelations;
        options.Lidarr = new(LidarrUrl, LidarrApiKey, LidarrOutputDir);
        options.Authentication.SessionLifetime = WebSessionLifetime;
    }

    private Server.Authentication.AuthenticationOptions CreateAuthenticationOptions() => new()
    {
        Enabled = AuthenticationEnabled, Username = WebUsername,
        PasswordFile = WebPasswordFile, PasswordHash = WebPasswordHash,
        SessionLifetime = WebSessionLifetime, TrustedProxies = [.. TrustedProxies],
    };
}
