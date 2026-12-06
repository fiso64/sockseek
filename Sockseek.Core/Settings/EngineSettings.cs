
namespace Sockseek.Core.Settings;

/// Engine-lifetime settings — stable for the lifetime of a DownloadEngine instance.
/// Set once at construction; shared across all submissions.
/// Does NOT include display/UI concerns (see CliSettings).
public class EngineSettings
{
    // ── Soulseek connection ───────────────────────────────────────────────────

    [SettingOption("--user", "--username")]
    public string? Username { get; set; }

    [SettingOption("--pass", "--password", Secret = true)]
    [SettingOption("--password-file", CredentialFile = true)]
    public string? Password { get; set; }

    [SettingOption("-l", "--login", Secret = true, PerInvocation = true)]
    private static void ConfigureLogin(SettingWriter changes, string value)
    {
        var parts = value.Split(';', 2);
        changes.Set(nameof(Username), parts[0]);
        changes.Set(nameof(Password), parts.Length > 1 ? parts[1] : "");
    }

    [SettingOption("--rl", "--random-login", PerInvocation = true)]
    public bool UseRandomLogin { get; set; }

    /// Accept incoming peer connections on <see cref="ListenPort"/>.
    [SettingOption("--listen")]
    public bool Listen { get; set; } = true;

    [SettingOption("--lp", "--port", "--listen-port")]
    [System.ComponentModel.DataAnnotations.Range(1, 65535, ErrorMessage = "{0} must be a TCP port between 1 and 65535.")]
    public int ListenPort { get; set; } = 49998;

    [SettingOption("--cto", "--connect-timeout")]
    public int ConnectTimeout { get; set; } = 20_000;

    /// Daemons can recover from server kicks on their own; foreground CLI runs should fail
    /// clearly so they do not fight another client using the same Soulseek account.
    public bool AutoReconnectAfterKickedFromServer { get; set; }

    // ── Sharing ───────────────────────────────────────────────────────────────

    [SettingOption("--user-description")]
    [SettingReloadable]
    public string? UserDescription { get; set; } = "Using Sockseek: https://github.com/fiso64/sockseek";

    // ── Concurrency ───────────────────────────────────────────────────────────

    [SettingOption("--cs", "--concurrent-searches")]
    public int ConcurrentSearches { get; set; } = 2;

    [SettingOption("--ce", "--concurrent-extractors")]
    public int ConcurrentExtractors { get; set; } = 4;

    /// The size of the job and peer-request pools (see DownloadSlots). Not a
    /// user option; tests lower it.
    internal int ConcurrentJobs { get; set; } = 20;

    [SettingOption("--spt", "--searches-per-time")]
    public int SearchesPerTime { get; set; } = 34;

    [SettingOption("--srt", "--searches-renew-time")]
    public int SearchRenewTime { get; set; } = 220;

    // ── Logging ───────────────────────────────────────────────────────────────

    /// Verbosity level for the engine's own log output.
    /// The CLI reads this to configure the console logger.
    // The daemon always logs debug messages: only trace changes anything there.
    [SettingOption("-v", "--debug", "--verbose", FixedValue = "Debug", PerInvocation = true)]
    [SettingOption("-vv", "--trace", FixedValue = "Trace")]
    public Microsoft.Extensions.Logging.LogLevel LogLevel { get; set; } = LogLevel.Information;

    public bool ReportIntervalProgress { get; set; } = true;

    [SettingOption("--lf", "--log-file")]
    public string? LogFilePath { get; set; }

    // ── Testing / mock ────────────────────────────────────────────────────────

    [SettingOption("--mock-files-dir", OperatorOnly = true, PerInvocation = true)]
    public string? MockFilesDir { get; set; }

    /// Read audio tags from mock files; off only reads file names.
    /// A local mock library represents a single source.
    public int DefaultMinGroupShares => string.IsNullOrEmpty(MockFilesDir) ? SearchSettings.DefaultMinShares : 1;

    [SettingOption("--mock-files-read-tags", OperatorOnly = true, PerInvocation = true)]
    public bool MockFilesReadTags { get; set; } = true;

    [SettingOption("--mock-files-slow", OperatorOnly = true, PerInvocation = true)]
    public bool MockFilesSlow { get; set; }

    [SettingOption("--mock-files-fail-downloads", OperatorOnly = true, PerInvocation = true)]
    public int MockFilesFailDownloads { get; set; }
    [SettingOption("--user-picture")]
    [SettingReloadable]
    public string? UserPicturePath { get; set; }
    public SharingSettings Sharing { get; set; } = new();
    public UploadSettings Uploads { get; set; } = new();
    public ChatSettings Chat { get; set; } = new();
    public PeerRestrictionSettings PeerRestrictions { get; set; } = new();
}
