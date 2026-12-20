using Sockseek.Core.Settings;
using Sockseek.Persistence.Write;
using Sockseek.Api;
using Soulseek;

namespace Sockseek.Server;

public sealed class ServerOptions
{
    public WebUiOptions WebUi { get; set; } = new();
    public System.Reflection.Assembly? WebAssetsAssembly { get; init; }
    public string? WebUiDirectory { get; set; }
    public bool ServeDocumentation { get; set; } = true;
    /// <summary>Ask GitHub daily for a newer release. Off unless the host asks: the `sockseek daemon` launcher does.</summary>
    public bool CheckForUpdates { get; set; }
    /// <summary>Also download which albums and tracks belong to which artist and album, with the full suggestion index they refer to.</summary>
    public bool IndexRelations { get; set; }
    public LidarrOptions Lidarr { get; set; } = new();
    public string Name { get; set; } = "Sockseek";
    public Authentication.AuthenticationOptions Authentication { get; set; } = new();
    /// <summary>Maximum time allowed for graceful connection and service shutdown.</summary>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public EngineSettings Engine { get; set; } = new();
    /// <summary>
    /// Optional full operator replacement. Prefer sparse profiles/launch patches;
    /// when supplied, every value in this object is treated as intentional.
    /// </summary>
    public DownloadSettings? DefaultDownload { get; set; }
    public DownloadSettingsPatchDto? OperatorDownloadSettings { get; set; }
    public DownloadSettingsPatchDto? LaunchDownloadSettings { get; set; }
    public IReadOnlyList<string> LaunchProfileNames { get; set; } = [];
    public ProfileCatalog Profiles { get; set; } = ProfileCatalog.Empty;
    public string? ConfigDir { get; set; }
    public Func<EngineSettings, ISoulseekClient>? ClientFactory { get; set; }
    /// <summary>Optional transport instrumentation, applied to the production client too.</summary>
    public Func<ISoulseekClient, ISoulseekClient>? ClientDecorator { get; set; }
    public ServerPersistenceOptions Persistence { get; set; } = new();

    /// <summary>A copy that keeps today's values when a reload writes new ones, to compare with afterwards.</summary>
    internal ServerOptions Snapshot()
    {
        var copy = (ServerOptions)MemberwiseClone();
        copy.Authentication = Authentication.Snapshot();
        return copy;
    }
}

/// <param name="SearchCompletions">Suggest artists, albums and tracks while typing, from an index the daemon downloads.</param>
/// <param name="SearchCompletionIndex">Which index to download, standard or full; null asks in the web UI first.</param>
/// <param name="SearchCompletionCovers">Show album covers and artist pictures beside suggestions, fetched by the daemon from Deezer, the Cover Art Archive or fanart.tv.</param>
public sealed record WebUiOptions(string Theme = "flat", string ColorScheme = "dark", string DefaultSearchMode = "album",
    string DefaultSort = "relevance", bool FileTypeLabels = true, bool SidebarIcons = false,
    bool SearchCompletions = true,
    bool SearchCompletionCovers = false,
    string? SearchCompletionIndex = null);

/// <summary>The Lidarr whose wanted albums this server finds. Used when its address and key are set.</summary>
/// <param name="OutputDir">Where its albums are downloaded to, instead of where other albums are.</param>
public sealed record LidarrOptions(string? Url = null, string? ApiKey = null, string? OutputDir = null)
{
    public bool HasUrl => !string.IsNullOrWhiteSpace(Url);
    public bool HasApiKey => !string.IsNullOrWhiteSpace(ApiKey);
    public bool IsConfigured => HasUrl && HasApiKey;
}

public sealed class ServerPersistenceOptions
{
    public bool Enabled { get; set; }
    public string? DataDirectory { get; set; }
    public int CommandQueueCapacity { get; set; } = 2_048;
    public int BackgroundCommandQueueCapacity { get; set; } = 2_048;
    public int ProgressEntityCapacity { get; set; } = 512;
    public int SearchMutationQueueCapacity { get; set; } = 256;
    public int SearchResultFlushCount { get; set; } = PersistenceWriterOptions.DefaultSearchResultFlushCount;
    public TimeSpan SearchResultFlushInterval { get; set; } = TimeSpan.FromMilliseconds(200);
    public TimeSpan TransferProgressFlushInterval { get; set; } = TimeSpan.FromSeconds(3);
    public bool RetentionEnabled { get; set; } = true;
    public TimeSpan RetentionInterval { get; set; } = TimeSpan.FromHours(24);
    public TimeSpan? CompletedJobHistoryAge { get; set; }
    public TimeSpan? UnsuccessfulJobHistoryAge { get; set; }
    public TimeSpan? SearchResultAge { get; set; } = TimeSpan.FromDays(30);
    public TimeSpan? TransferHistoryAge { get; set; }
    public TimeSpan? PrivateMessageHistoryAge { get; set; }
    public TimeSpan? RoomMessageHistoryAge { get; set; } = TimeSpan.FromDays(30);
    public int RetentionBatchSize { get; set; } = 500;
    public TimeSpan DrainTimeout { get; set; } = TimeSpan.FromSeconds(15);
}

/// <summary>
/// Reads and changes the daemon's settings. Implemented by the host that owns
/// configuration; a server embedded without one has no editable settings.
/// </summary>
public interface IDaemonSettingsEditor
{
    /// False when the operator has turned remote settings off: nothing below may then be called.
    bool Enabled { get; }
    DaemonSettingsDto Read();
    /// <exception cref="ArgumentException">A change is unknown, locked or invalid; nothing was stored.</exception>
    /// <exception cref="InvalidOperationException">The changes were stored but could not be applied.</exception>
    Task<DaemonSettingsDto> UpdateAsync(DaemonSettingsUpdateDto update, CancellationToken cancellationToken);
    /// Restarts the daemon in place with its current configuration.
    /// <exception cref="ArgumentException">The configuration is invalid or its new address cannot be used.</exception>
    /// <exception cref="InvalidOperationException">This host cannot restart itself.</exception>
    Task RestartAsync(CancellationToken cancellationToken);
}
